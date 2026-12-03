using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>A folder of the NAS that UrsaNAS mounts in a container.</summary>
/// <param name="Target">Where it appears in the container.</param>
/// <param name="MountPoint">Where the file system holding the folder was mounted when it was added.</param>
/// <param name="Place">The share, or the mounted drive, it was chosen in.</param>
/// <param name="Path">The folder on the NAS.</param>
public sealed record LxcMount(string Target, bool ReadOnly, string MountPoint, string Place, string Path);

/// <summary>
/// Folders of the NAS mounted in a container, chosen in a share or on a mounted drive (remote storage excluded). No part of the
/// path may be a link: whoever can write to a parent folder could otherwise point it anywhere on the NAS. In an unprivileged
/// container the mount is ID-mapped, so that inside the folder the accounts of the container have the numbers of the accounts
/// of the NAS, root included.
/// </summary>
public sealed partial class LxcService
{
    /// <summary>File systems whose folders can be mounted in a container with other ID numbers.</summary>
    static readonly string[] FolderFileSystems = ["ext4", "xfs", "btrfs", "zfs"];

    string MountInfoPath => cfg["Backup:MountInfo"] ?? "/proc/self/mountinfo";

    public async Task<IReadOnlyList<LxcFolder>> FoldersAsync(string name, CancellationToken ct = default)
    {
        await RequireAsync(name, ct);
        var list = new List<LxcFolder>();
        foreach (var m in ReadMounts(name))
        {
            string? problem = null;
            try { await CheckMountAsync(m, ct); }
            catch (OperationException e) { problem = e.Message; }
            list.Add(new LxcFolder(m.Path, m.Target, m.ReadOnly, problem));
        }
        return list;
    }

    public Task AddFolderAsync(string name, AddLxcFolderRequest r)
    {
        if (LxcRules.ValidateFolder(r) is { } e) throw new OperationException(e);
        return ChangeFoldersAsync(name, (c, lines) => AddMountAsync(c, lines, r));
    }

    /// <summary>Changes a folder of the container (its folder on the NAS, its path in the container or its access) in a single step: nothing changes when the new one is refused.</summary>
    public Task UpdateFolderAsync(string name, string oldTarget, AddLxcFolderRequest r)
    {
        if ((LxcRules.ValidateTarget(oldTarget) ?? LxcRules.ValidateFolder(r)) is { } e) throw new OperationException(e);
        return ChangeFoldersAsync(name, (c, lines) =>
        {
            if (!LxcParser.Mounts(lines).Any(m => m.Target == oldTarget))
                throw new OperationException(Msg.F("The container does not have a NAS folder on {0}.", oldTarget));
            return AddMountAsync(c, LxcParser.RemoveMount(lines, oldTarget), r);
        });
    }

    async Task<List<string>> AddMountAsync(LxcConfig c, List<string> lines, AddLxcFolderRequest r)
    {
        {
            if (LxcParser.Mounts(lines).Any(m => m.Target == r.Target)
                || LxcParser.MountEntries(lines).Any(x => x.Target.Trim('/') == LxcParser.EntryTarget(r.Target)))
                throw new OperationException(Msg.F("The container's configuration already mounts something on {0}.", r.Target));
            // Mounted after it, the new folder would cover the one inside it, which the check of a start could not find.
            if (LxcParser.Mounts(lines).FirstOrDefault(m => m.Target.StartsWith(r.Target + "/", StringComparison.Ordinal)) is { } inner)
                throw new OperationException(Msg.F("Remove the folder on {1} first: a folder on {0} would hide it.", r.Target, inner.Target));
            var ct = CancellationToken.None;
            var root = await RootAsync(r.Place, ct);
            var path = r.Path.Length == 0 ? root : root + "/" + r.Path;
            var mountPoint = CheckFolder(root, path);
            return LxcParser.AddMount(lines, new LxcMount(r.Target, r.ReadOnly, mountPoint, r.Place, path), c.Privileged);
        }
    }

    public Task RemoveFolderAsync(string name, string target) => ChangeFoldersAsync(name, (_, lines) =>
    {
        if (!LxcParser.Mounts(lines).Any(m => m.Target == target))
            throw new OperationException(Msg.F("The container does not have a NAS folder on {0}.", target));
        return Task.FromResult(LxcParser.RemoveMount(lines, target));
    });

    async Task ChangeFoldersAsync(string name, Func<LxcConfig, List<string>, Task<List<string>>> change)
    {
        await _configGate.WaitAsync();
        try
        {
            var ct = CancellationToken.None;
            EnsureNotBusy(name);
            await RequireAsync(name, ct);
            var c = ReadConfig(name);
            if (!c.Managed) throw new OperationException(Msg.F("UrsaNAS did not create the container “{0}”: its settings are not changed here.", name));
            if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before changing its NAS folders."));
            var lines = await change(c, (await File.ReadAllLinesAsync(ConfigFile(name), ct)).ToList());
            lines = LxcParser.SetCheckHooks(lines, LxcParser.Mounts(lines).Count > 0 ? CheckCommand : null);
            WriteConfig(name, lines);
            // The start at boot waits for the disks of the folders.
            if (await UnitEnabledAsync(name, ct)) await EnableAutostartAsync(name, c.RootFs, MountPaths(name), true, ct);
        }
        finally { _configGate.Release(); }
    }

    IReadOnlyList<LxcMount> ReadMounts(string name)
    {
        try { return LxcParser.Mounts(File.ReadAllLines(ConfigFile(name))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    IReadOnlyList<string> MountPaths(string name) => ReadMounts(name).Select(m => m.Path).ToList();

    /// <summary>The folder of a share, or a mounted drive. Remote storage is neither.</summary>
    async Task<string> RootAsync(string place, CancellationToken ct)
    {
        if (place.StartsWith('/')) return backup.ValidateTarget(place);
        if (Rules.ValidateShareName(place) is { } e) throw new OperationException(e);
        return (await acl.SharePathAsync(place, ct)).Replace((char)92, '/').TrimEnd('/');
    }

    /// <summary>Refuses a folder that cannot be mounted; returns where the file system holding it is mounted.</summary>
    string CheckFolder(string root, string path)
    {
        // '|' separates the parts of our own comment in the configuration file.
        if (path.Contains('|') || path.Any(char.IsControl)) throw new OperationException(Msg.F("The folder “{0}” cannot be mounted in a container.", path));
        if (!Directory.Exists(path)) throw new OperationException(Msg.F("The folder “{0}” does not exist.", path));
        for (var part = path; part.Length >= root.Length; part = ParentOf(part))
            if (new DirectoryInfo(part).LinkTarget is not null)
                throw new OperationException(Msg.F("“{0}” is a link: a container only receives real folders.", part));
        var mount = Holding(path, Mounts());
        if (mount is null || !FolderFileSystems.Contains(mount.FileSystem))
            throw new OperationException(Msg.F("A container needs a Linux file system (ext4, XFS, Btrfs or ZFS) for a NAS folder; “{0}” is on {1}.", path, mount?.FileSystem ?? "?"));
        return mount.MountPoint;
    }

    /// <summary>
    /// The folder must still be in its share or drive, on the file system it was on: with its disk unmounted, an empty
    /// folder left behind would otherwise be mounted instead.
    /// </summary>
    async Task CheckMountAsync(LxcMount m, CancellationToken ct)
    {
        var root = await RootAsync(m.Place, ct);
        if (m.Path != root && !m.Path.StartsWith(root + "/", StringComparison.Ordinal))
            throw new OperationException(Msg.F("The share “{0}” has moved: remove the folder “{1}” from the container, then add it again.", m.Place, m.Path));
        if (CheckFolder(root, m.Path) != m.MountPoint)
            throw new OperationException(Msg.F("The disk of the folder “{0}” is not mounted where it was: mount it, or remove the folder from the container and add it again.", m.Path));
    }

    // The fake mode has one file system, whatever the machine it runs on.
    IReadOnlyList<MountEntry> Mounts() =>
        Fake ? [new MountEntry("/", "ext4", "fake")]
            : File.Exists(MountInfoPath) ? MountTable.Parse(File.ReadAllText(MountInfoPath)) : [];

    /// <summary>The mounted file system a path is on: the deepest one, and the last mounted when several are at the same place.</summary>
    static MountEntry? Holding(string path, IReadOnlyList<MountEntry> mounts) =>
        mounts.Where(m => m.MountPoint == "/" || path == m.MountPoint || path.StartsWith(m.MountPoint.TrimEnd('/') + "/", StringComparison.Ordinal))
            .Reverse().MaxBy(m => m.MountPoint.Length);
}
