using System.Globalization;
using System.Text.RegularExpressions;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// The images kept on the NAS. The "download" template of LXC keeps a copy of every image it installs and creates the next
/// containers from it until it expires. There are two caches: the system's, for privileged containers, and one of their own for
/// unprivileged containers. A container has its own files: deleting a copy changes no container.
/// </summary>
public sealed partial class LxcService
{
    /// <summary>The container made to download an image, in a folder of its own: it is destroyed right after.</summary>
    const string ImageContainer = "ursanas-image";
    const string DownloadFolder = ".ursanas-download";
    const string ImageFile = "rootfs.tar.xz";

    static readonly Regex BuildPattern = new("^[0-9]{8}_[0-9]{2}:[0-9]{2}\\z", RegexOptions.CultureInvariant);

    string SystemCache => cfg["Lxc:SystemCacheDir"] ?? (Fake ? FakeRoot + "/.system-cache" : "/var/cache/lxc");
    string CacheFor(bool privileged) => privileged ? SystemCache : UnprivilegedCache;

    static string[] ImageParts(string distribution, string release) => ["download", distribution, release, "amd64", "default"];

    static string ImageFolder(string cache, string distribution, string release) =>
        cache + "/" + string.Join('/', ImageParts(distribution, release));

    // The cache of unprivileged containers can be written by their account: a link found in it is never followed.
    static IEnumerable<string> Folders(string parent) =>
        !Directory.Exists(parent) ? []
            : new DirectoryInfo(parent).EnumerateDirectories().Where(d => d.LinkTarget is null).Select(d => d.Name).Order(StringComparer.Ordinal);

    static bool IsRealImage(string cache, string distribution, string release)
    {
        var path = cache;
        foreach (var part in ImageParts(distribution, release))
        {
            path += "/" + part;
            var folder = new DirectoryInfo(path);
            if (!folder.Exists || folder.LinkTarget is not null) return false;
        }
        var file = new FileInfo(path + "/" + ImageFile);
        return file.Exists && file.LinkTarget is null;
    }

    static string? SmallText(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.LinkTarget is null && file.Length <= 100 ? File.ReadAllText(path).Trim() : null;
    }

    public IReadOnlyList<LxcCachedImage> CachedImages()
    {
        var list = new List<LxcCachedImage>();
        foreach (var privileged in new[] { false, true })
        {
            var cache = CacheFor(privileged);
            foreach (var distribution in Folders(cache + "/download"))
                foreach (var release in Folders(cache + "/download/" + distribution))
                {
                    if (!LxcRules.IsImage(distribution, release) || !IsRealImage(cache, distribution, release)) continue;
                    var folder = ImageFolder(cache, distribution, release);
                    var size = new DirectoryInfo(folder).EnumerateFiles().Where(f => f.LinkTarget is null).Sum(f => f.Length);
                    var build = SmallText(folder + "/build_id");
                    DateTimeOffset? expires = long.TryParse(SmallText(folder + "/expiry"), NumberStyles.None, CultureInfo.InvariantCulture, out var s)
                        && s <= 253_402_300_799 ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
                    list.Add(new LxcCachedImage(distribution, release, privileged, size,
                        build is not null && BuildPattern.IsMatch(build) ? build : null, expires));
                }
        }
        return list.OrderBy(i => i.Distribution, StringComparer.Ordinal).ThenBy(i => i.Release, StringComparer.Ordinal)
            .ThenBy(i => i.Privileged).ToList();
    }

    public async Task DeleteImageAsync(string distribution, string release, bool privileged)
    {
        if (!LxcRules.IsImage(distribution, release)) throw new OperationException(Msg.F("Choose a distribution and a version."));
        // Not while a creation or a download reads or writes the cache.
        await Gated(() =>
        {
            RemoveImage(CacheFor(privileged), distribution, release);
            return Task.CompletedTask;
        });
    }

    public async Task DeleteAllImagesAsync() =>
        await Gated(() =>
        {
            foreach (var i in CachedImages()) RemoveImage(CacheFor(i.Privileged), i.Distribution, i.Release);
            return Task.CompletedTask;
        });

    static void RemoveImage(string cache, string distribution, string release)
    {
        if (!IsRealImage(cache, distribution, release))
            throw new OperationException(Msg.F("The image “{0}” is not on the NAS.", distribution + " " + release));
        var folder = ImageFolder(cache, distribution, release);
        Directory.Delete(folder, true);
        // The folders above (architecture, version, distribution) go too when they hold nothing else.
        for (var i = 0; i < 3; i++)
        {
            folder = ParentOf(folder);
            if (Directory.EnumerateFileSystemEntries(folder).Any()) break;
            Directory.Delete(folder);
        }
    }

    /// <summary>
    /// Downloads an image, or its latest version. LXC has no command for that alone: a container is created in a folder of its
    /// own, with a cache of its own, then destroyed. So the download is checked by LXC as for any creation, and the copy the NAS
    /// has is replaced only once the new one is complete.
    /// </summary>
    public async Task DownloadImageAsync(LxcImageRequest r)
    {
        if (!HostPlatform.IsOfficial(cfg)) throw new OperationException(Msg.F("Containers are not supported on this processor architecture."));
        if (!LxcRules.IsImage(r.Distribution, r.Release)) throw new OperationException(Msg.F("Choose a distribution and a version."));
        await Gated(() => DownloadImageCoreAsync(r));
    }

    async Task DownloadImageCoreAsync(LxcImageRequest r)
    {
        // A download goes on even if the page that asked for it is closed.
        var ct = CancellationToken.None;
        if ((await StatusAsync(ct)).State != LxcHostState.Ready) throw new OperationException(Msg.F("The container tools (LXC) are not installed."));
        var cache = CacheFor(r.Privileged);
        if (r.Privileged) Directory.CreateDirectory(cache);
        else
        {
            ReserveIdRange();
            await PrepareImageCacheAsync(ct);
        }

        var work = cache + "/" + DownloadFolder; // in the cache, so that the new copy is moved into place at once
        RemoveWorkFolder(work); // left over when the agent stopped during a download
        var conf = Path.GetTempFileName();
        try
        {
            string lxcPath = work + "/lxc", staging = work + "/cache";
            Directory.CreateDirectory(lxcPath);
            Directory.CreateDirectory(staging);
            await Ok("chmod", ["0755", work, lxcPath, staging], "Preparing the image cache", ct);
            if (!r.Privileged) await Ok("chown", [$"{IdBase}:{IdBase}", staging], "Preparing the image cache", ct);

            string[] lines = r.Privileged
                ? ["lxc.net.0.type = empty"]
                : ["lxc.net.0.type = empty", $"lxc.idmap = u 0 {IdBase} {IdCount}", $"lxc.idmap = g 0 {IdBase} {IdCount}"];
            await File.WriteAllLinesAsync(conf, lines, ct);
            try
            {
                await Ok("sh", WithUmask("env", ["LXC_CACHE_PATH=" + staging, "lxc-create", "-P", lxcPath, "-n", ImageContainer, "-f", conf,
                    "-t", "download", "--", "-d", r.Distribution, "-r", r.Release, "-a", "amd64"]), "Downloading the image", ct);
            }
            finally { await run.RunAsync("lxc-destroy", ["-P", lxcPath, "-n", ImageContainer], ct: ct); }

            if (!IsRealImage(staging, r.Distribution, r.Release))
                throw new OperationException(Msg.F("The image “{0}” could not be downloaded.", r.Distribution + " " + r.Release));
            await InstallImageAsync(cache, work, r, ct);
        }
        finally
        {
            RemoveWorkFolder(work);
            try { File.Delete(conf); } catch (IOException) { }
        }
    }

    async Task InstallImageAsync(string cache, string work, LxcImageRequest r, CancellationToken ct)
    {
        var target = ImageFolder(cache, r.Distribution, r.Release);
        var parents = new List<string>();
        var path = cache;
        foreach (var part in ImageParts(r.Distribution, r.Release)[..^1])
        {
            path += "/" + part;
            if (new DirectoryInfo(path).LinkTarget is not null)
                throw new OperationException(Msg.F("The image “{0}” could not be downloaded.", r.Distribution + " " + r.Release));
            Directory.CreateDirectory(path);
            parents.Add(path);
        }
        // As the template leaves them: it must still be able to add images, as the container's root for the unprivileged cache.
        await Ok("chmod", ["0755", .. parents], "Preparing the image cache", ct);
        if (!r.Privileged) await Ok("chown", [$"{IdBase}:{IdBase}", .. parents], "Preparing the image cache", ct);

        var old = work + "/old";
        var replaced = Directory.Exists(target);
        if (replaced) Directory.Move(target, old);
        try { Directory.Move(ImageFolder(work + "/cache", r.Distribution, r.Release), target); }
        catch
        {
            if (replaced) Directory.Move(old, target);
            throw;
        }
    }

    static void RemoveWorkFolder(string work)
    {
        try
        {
            var folder = new DirectoryInfo(work);
            if (folder.LinkTarget is not null) folder.Delete();
            else if (folder.Exists) folder.Delete(true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
