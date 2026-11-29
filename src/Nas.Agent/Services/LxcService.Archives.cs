using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// The settings written at the start of an archive. The configuration file of the container is not in the archive: a line of it
/// can run commands as root on the NAS. A restore writes a new one from these few values, each checked.
/// </summary>
public sealed record LxcSheet(string Format, string Name, DateTimeOffset Created, string Arch, bool Privileged, string? Bridge,
    int? MemoryMb, int? Cpus, long SizeBytes, string? Distribution, IReadOnlyList<string> Folders)
{
    public const string CurrentFormat = "ursanas-lxc/1";

    /// <summary>The values of <c>lxc.arch</c> that mean the processor UrsaNAS runs containers on.</summary>
    static readonly string[] Architectures = ["linux64", "x86_64", "amd64"];

    /// <summary>Reads and checks a sheet: it comes from a file anyone may have written.</summary>
    public static (LxcSheet? Sheet, string? Problem) Parse(byte[]? json)
    {
        var invalid = Msg.F("This file is not a container archive made by UrsaNAS.");
        if (json is null) return (null, invalid);
        LxcSheet? s;
        try { s = JsonSerializer.Deserialize<LxcSheet>(json); }
        catch (JsonException) { return (null, invalid); }
        if (s is not { Format: CurrentFormat, Folders.Count: <= 200, SizeBytes: >= 0 } || !LxcRules.IsName(s.Name)
            || s.Folders.Any(f => f is not { Length: <= 600 } || f.Any(char.IsControl))
            || LxcRules.ValidateSettings(new LxcSettings(false, s.MemoryMb, s.Cpus, s.Bridge, null)) is not null)
            return (null, invalid);
        if (!Architectures.Contains(s.Arch)) return (s, Msg.F("This archive holds a container made for another processor architecture."));
        return (s, null);
    }
}

/// <summary>
/// Export and restore of containers. One runs at a time, in the background: it goes on when the page that asked for it is
/// closed, and meanwhile nothing else changes that container.
/// </summary>
public sealed partial class LxcService
{
    readonly object _jobLock = new();
    LxcJob? _job;
    CancellationTokenSource? _jobCancel;
    volatile string? _creating; // the container a creation is making

    /// <summary>
    /// The results of the latest scheduled exports: the task reads each one by its identifier, even after it was closed in the
    /// interface or another export or restore took its place.
    /// </summary>
    readonly List<LxcJob> _results = [];
    const int KeptResults = 20;

    /// <summary>Ends when the export or restore in progress does.</summary>
    public Task JobTask { get; private set; } = Task.CompletedTask;

    /// <summary>The free space of the file system holding a folder.</summary>
    public Func<string, long> FreeSpace { get; set; } = folder => new DriveInfo(folder).AvailableFreeSpace;

    /// <summary>A restore stops before the disk it writes to has less than this left.</summary>
    long RestoreMargin => (long.TryParse(cfg["Lxc:RestoreMarginMb"], out var mb) ? mb : 1024) << 20;

    public IReadOnlyList<LxcJob> Jobs()
    {
        lock (_jobLock) return _job is null ? [] : [_job];
    }

    public void CancelJob(string id)
    {
        lock (_jobLock)
            if (_job is { State: LxcJobState.Running } j && j.Id == id) _jobCancel?.Cancel();
    }

    /// <summary>The export or restore in progress with this identifier, or the result of a scheduled export; null when unknown.</summary>
    public LxcJob? JobById(string id)
    {
        lock (_jobLock) return _job is { } j && j.Id == id ? j : _results.FirstOrDefault(r => r.Id == id);
    }

    /// <summary>Removes a finished export or restore from what the interface shows.</summary>
    public void DismissJob(string id)
    {
        lock (_jobLock)
            if (_job is { State: not LxcJobState.Running } j && j.Id == id) _job = null;
    }

    /// <summary>Stops what runs and waits for it to clean up: used when the agent stops.</summary>
    public void StopJobs()
    {
        lock (_jobLock) _jobCancel?.Cancel();
        try { JobTask.Wait(TimeSpan.FromSeconds(60)); }
        catch (AggregateException) { }
    }

    bool Busy(string name)
    {
        lock (_jobLock) return _job is { State: LxcJobState.Running } j && j.Name == name;
    }

    void EnsureNotBusy(string name)
    {
        if (Busy(name)) throw new OperationException(Msg.F("An export or a restore of the container “{0}” is in progress.", name));
    }

    void EnsureNoJob()
    {
        lock (_jobLock)
            if (_job is { State: LxcJobState.Running })
                throw new OperationException(Msg.F("Another export or restore is in progress: wait for it to end."));
    }

    void Update(Func<LxcJob, LxcJob> change)
    {
        lock (_jobLock) if (_job is not null) _job = change(_job);
    }

    void Step(LxcJobStep step) => Update(j => j with { Step = step, Percent = null });

    void Progress(long done, long total)
    {
        if (total <= 0) return;
        var percent = (int)Math.Clamp(done * 100 / total, 0, 99);
        Update(j => j.Percent == percent ? j : j with { Percent = percent });
    }

    /// <param name="scheduledId">The identifier of a scheduled export, whose result is kept.</param>
    void Run(LxcJobKind kind, string name, string file, Func<CancellationToken, Task> work, string? scheduledId = null)
    {
        var cancel = new CancellationTokenSource();
        lock (_jobLock)
        {
            _job = new LxcJob(scheduledId ?? Guid.NewGuid().ToString("N"), kind, name, LxcJobState.Running, LxcJobStep.Preparing, null, file,
                null, null);
            _jobCancel = cancel;
        }
        JobTask = Task.Run(async () =>
        {
            var state = LxcJobState.Done;
            string? error = null;
            try { await work(cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { state = LxcJobState.Cancelled; }
            catch (Exception e) { (state, error) = (LxcJobState.Failed, e.Message); }
            // Last: until then, the container stays busy.
            lock (_jobLock)
            {
                Update(j => j with { State = state, Error = error, Percent = state == LxcJobState.Done ? 100 : null });
                if (scheduledId is null || _job is null) return;
                _results.Add(_job);
                if (_results.Count > KeptResults) _results.RemoveAt(0);
            }
        });
    }

    // ---- Places

    /// <summary>A folder of a share, of a mounted drive or of mounted remote storage, without a link on the way.</summary>
    async Task<string> ArchiveFolderAsync(string place, string path, CancellationToken ct)
    {
        var root = place.StartsWith('/') ? backup.ValidatePlace(place) : await RootAsync(place, ct);
        var folder = path.Length == 0 ? root : root + "/" + path;
        if (!Directory.Exists(folder)) throw new OperationException(Msg.F("The folder “{0}” does not exist.", folder));
        for (var part = folder; part.Length > root.Length; part = ParentOf(part))
            if (new DirectoryInfo(part).LinkTarget is not null)
                throw new OperationException(Msg.F("“{0}” is a link: choose a real folder.", part));
        return folder;
    }

    /// <summary>Anything mounted in the container's files would go in the archive although it is not part of the container.</summary>
    void EnsureNothingMounted(string rootfs)
    {
        if (Mounts().FirstOrDefault(m => m.MountPoint == rootfs || m.MountPoint.StartsWith(rootfs + "/", StringComparison.Ordinal)) is { } m)
            throw new OperationException(Msg.F("Something is mounted in the files of the container ({0}): unmount it on the NAS first.", m.MountPoint));
    }

    // ---- Export

    public async Task ExportAsync(string name, ExportLxcRequest r)
    {
        if (LxcRules.ValidateExport(r) is { } e) throw new OperationException(e);
        var ct = CancellationToken.None;
        await _configGate.WaitAsync(ct);
        try
        {
            EnsureNoJob();
            if (r.JobId is not null && JobById(r.JobId) is not null) throw new OperationException(Msg.F("Unknown setting."));
            await RequireAsync(name, ct);
            var config = ReadConfig(name);
            if (!config.Managed) throw new OperationException(Msg.F("UrsaNAS did not create the container “{0}”: it cannot be exported here.", name));
            var state = await StateAsync(name, ct);
            if (state is not ("running" or "stopped")) throw new OperationException(Msg.F("The container must be running or stopped to be exported."));
            var rootfs = config.RootFs;
            if (!rootfs.EndsWith("/rootfs", StringComparison.Ordinal) || !Directory.Exists(rootfs) || new DirectoryInfo(rootfs).LinkTarget is not null)
                throw new OperationException(Msg.F("The files of the container were not found in a folder “rootfs”: {0}", rootfs));
            EnsureNothingMounted(rootfs);
            var folder = await ArchiveFolderAsync(r.Place, r.Path, ct);
            if ((folder + "/").StartsWith(rootfs + "/", StringComparison.Ordinal))
                throw new OperationException(Msg.F("The archive cannot be written in the files of the container itself."));
            var file = folder + "/" + name + "_" + DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture)
                + (r.Tag is null ? "" : "_auto-" + r.Tag) + LxcRules.ArchiveExtension;
            if (File.Exists(file)) throw new OperationException(Msg.F("The file “{0}” already exists.", file));
            var sheet = new LxcSheet(LxcSheet.CurrentFormat, name, DateTimeOffset.UtcNow, ReadArch(name), config.Privileged, Bridge(config),
                config.MemoryMb, config.Cpus, 0, Distribution(rootfs),
                ReadMounts(name).Select(m => m.Path + " → " + m.Target).ToList());
            Run(LxcJobKind.Export, name, file, async cancel =>
            {
                await ExportCoreAsync(name, sheet, rootfs, file, state == "running", cancel);
                // Only after a new archive was written: a failure must never reduce what remains.
                if (r.Tag is not null) ApplyRetention(name, r.Tag, r.Keep, file);
            }, r.JobId);
        }
        finally { _configGate.Release(); }
    }

    /// <summary>
    /// The archives to delete among the files of a folder: those a task made of this container, beyond the ones to keep. The
    /// archive just written is one of those kept, whatever the clock said. Any other name is left alone.
    /// </summary>
    public static IReadOnlyList<string> ExpiredArchives(IEnumerable<string> files, string name, string tag, int keep, string written)
    {
        if (tag.Length == 0 || keep < 1) return [];
        var mine = new Regex($@"^{Regex.Escape(name)}_\d{{4}}-\d{{2}}-\d{{2}}_\d{{6}}_auto-{Regex.Escape(tag)}{Regex.Escape(LxcRules.ArchiveExtension)}\z",
            RegexOptions.CultureInvariant);
        return files.Where(f => f != written && mine.IsMatch(f)).OrderByDescending(f => f, StringComparer.Ordinal).Skip(keep - 1).ToList();
    }

    /// <summary>A failure here does not undo the export: it is reported with its result.</summary>
    void ApplyRetention(string name, string tag, int keep, string written)
    {
        var deleted = new List<string>();
        try
        {
            var folder = ParentOf(written);
            // Links are left alone: only files the export itself could have written.
            var files = new DirectoryInfo(folder).EnumerateFiles().Where(f => f.LinkTarget is null).Select(f => f.Name).ToList();
            foreach (var old in ExpiredArchives(files, name, tag, keep, Path.GetFileName(written)))
            {
                File.Delete(folder + "/" + old);
                deleted.Add(old);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Update(j => j with { RetentionError = e.Message }); }
        Update(j => j with { Deleted = deleted });
    }

    string ReadArch(string name) =>
        File.ReadAllLines(ConfigFile(name)).Select(l => l.Split('=', 2)).LastOrDefault(p => p.Length == 2 && p[0].Trim() == "lxc.arch")?[1].Trim()
        ?? "linux64";

    async Task ExportCoreAsync(string name, LxcSheet sheet, string rootfs, string file, bool wasRunning, CancellationToken ct)
    {
        if (wasRunning)
        {
            Step(LxcJobStep.ShuttingDown);
            ct.ThrowIfCancellationRequested();
            // Never forced: a container that does not stop in time keeps running, and nothing is exported.
            var stop = await run.RunAsync("lxc-stop", ["-n", name, "-t", "60", "--nokill"], ct: CancellationToken.None);
            if (stop.ExitCode != 0) throw new OperationException(Msg.F("The container did not shut down: nothing was exported."));
        }
        try { await WriteArchiveAsync(name, sheet, rootfs, file, ct); }
        finally
        {
            // Also after a failure or a cancellation: the container goes back to how it was.
            if (wasRunning) await RestartAsync(name);
        }
    }

    async Task RestartAsync(string name)
    {
        Step(LxcJobStep.Restarting);
        await _configGate.WaitAsync();
        // The same start as from the interface: NAS folders are checked again.
        try { await StartAsync(name, CancellationToken.None); }
        catch (Exception e) { Update(j => j with { Warning = e.Message }); }
        finally { _configGate.Release(); }
    }

    async Task WriteArchiveAsync(string name, LxcSheet sheet, string rootfs, string file, CancellationToken ct)
    {
        Step(LxcJobStep.Preparing);
        ct.ThrowIfCancellationRequested();
        EnsureNothingMounted(rootfs);
        sheet = sheet with { SizeBytes = await AllocatedAsync(rootfs, ct) };

        var sheetDir = Directory.CreateTempSubdirectory("ursanas-lxc-sheet-").FullName;
        // A name nobody can guess, created only if nothing is there: written as root, in a folder others may write to.
        var partial = ParentOf(file) + "/." + Path.GetFileName(file) + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) + ".partial";
        var created = false;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(sheetDir, LxcArchiver.SheetFile), JsonSerializer.SerializeToUtf8Bytes(sheet), ct);
            Step(LxcJobStep.Archiving);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            // The archive holds everything the container knows, its passwords included.
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                await using var archive = new FileStream(partial, options);
                created = true;
                await archiver.PackAsync(sheetDir, ParentOf(rootfs), archive, done => Progress(done, sheet.SizeBytes), ct);
                archive.Flush(flushToDisk: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new OperationException(Msg.F("{0} failed: {1}", "Writing the archive", e.Message)); }
            if (await StateAsync(name, CancellationToken.None) != "stopped")
                throw new OperationException(Msg.F("The container was started during the export: the archive was not kept."));
            File.Move(partial, file); // never replaces a file
            created = false;
        }
        finally
        {
            if (created)
                try { File.Delete(partial); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(sheetDir, true); } catch (IOException) { }
        }
    }

    /// <summary>The space the files use: sparse files count for what they hold. An estimate, 0 when it cannot be told.</summary>
    async Task<long> AllocatedAsync(string folder, CancellationToken ct)
    {
        var r = await run.RunAsync("du", ["-s", "-B1", folder], ct: ct);
        return r.ExitCode == 0 && long.TryParse(r.StdOut.Split('\t', ' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0;
    }

    // ---- Archives

    /// <summary>What an archive says about the container it holds.</summary>
    public async Task<LxcArchive> ArchiveAsync(string place, string path, string file, CancellationToken ct = default)
    {
        var full = await ArchiveFileAsync(place, path, file, ct);
        var (sheet, problem) = await ReadSheetAsync(full, ct);
        var info = new FileInfo(full);
        return new LxcArchive(file, info.Length, sheet?.Name ?? "", sheet?.Created ?? new DateTimeOffset(info.LastWriteTimeUtc),
            sheet?.Privileged ?? false, sheet?.Bridge, sheet?.SizeBytes ?? 0, sheet?.Distribution, sheet?.Folders ?? [], problem);
    }

    /// <summary>The full path of an archive that exists and is not a link.</summary>
    async Task<string> ArchiveFileAsync(string place, string path, string file, CancellationToken ct)
    {
        if (LxcRules.ValidateExport(new ExportLxcRequest(place, path)) is { } e) throw new OperationException(e);
        if (!LxcRules.IsArchiveFile(file)) throw new OperationException(Msg.F("Choose an archive."));
        var full = await ArchiveFolderAsync(place, path, ct) + "/" + file;
        if (!File.Exists(full) || new FileInfo(full).LinkTarget is not null) throw new OperationException(Msg.F("The file “{0}” does not exist.", full));
        return full;
    }

    async Task<(LxcSheet? Sheet, string? Problem)> ReadSheetAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var archive = File.OpenRead(file);
            return LxcSheet.Parse(await archiver.ReadSheetAsync(archive, ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (null, Msg.F("{0} failed: {1}", "Reading the archive", e.Message)); }
    }

    // ---- Restore

    /// <summary>What a restore writes to, and what must go if it fails: only what it created itself.</summary>
    sealed class RestoreTarget
    {
        public string? Dataset, OwnFolder, ConfigDir;
    }

    public async Task RestoreAsync(RestoreLxcRequest r)
    {
        if (!HostPlatform.IsOfficial(cfg)) throw new OperationException(Msg.F("Containers are not supported on this processor architecture."));
        if (LxcRules.ValidateRestore(r) is { } e) throw new OperationException(e);
        var ct = CancellationToken.None;
        var file = await ArchiveFileAsync(r.Place, r.Path, r.File, ct);
        var (sheet, problem) = await ReadSheetAsync(file, ct);
        if (sheet is null || problem is not null) throw new OperationException(problem!);
        if (sheet.Privileged && !r.TrustPrivileged)
            throw new OperationException(Msg.F("This archive holds a privileged container: confirm that you trust where it comes from."));

        await _configGate.WaitAsync(ct);
        try
        {
            EnsureNoJob();
            var status = await StatusAsync(ct);
            if (status.State != LxcHostState.Ready) throw new OperationException(Msg.F("The container tools (LXC) are not installed."));
            // An existing container is never replaced.
            if (_creating == r.Name || (await NamesAsync(ct)).Contains(r.Name) || Directory.Exists(Path.Combine(LxcPath, r.Name)))
                throw new OperationException(Msg.F("A container named “{0}” already exists.", r.Name));
            var link = LinkFor(r.Bridge, status);
            var disk = string.IsNullOrEmpty(r.StorageDir) ? null : DiskFolderFor(r.StorageDir, r.Name);
            Run(LxcJobKind.Restore, r.Name, file, cancel => RestoreCoreAsync(r, sheet, file, link, disk, cancel));
        }
        finally { _configGate.Release(); }
    }

    async Task RestoreCoreAsync(RestoreLxcRequest r, LxcSheet sheet, string file, string link, string? diskFolder, CancellationToken ct)
    {
        var target = new RestoreTarget();
        try { await RestoreFilesAsync(r, sheet, file, link, diskFolder, target, ct); }
        catch
        {
            await DiscardAsync(target);
            throw;
        }
    }

    async Task RestoreFilesAsync(RestoreLxcRequest r, LxcSheet sheet, string file, string link, string? diskFolder, RestoreTarget target,
        CancellationToken ct)
    {
        var none = CancellationToken.None; // the preparation is short, and what it creates must be known to be removed
        if (!sheet.Privileged) ReserveIdRange();

        // Without a configuration file, LXC does not see a container yet: it appears only when everything has been checked.
        var configDir = LxcPath + "/" + r.Name;
        if (Directory.Exists(configDir)) throw new OperationException(Msg.F("A container named “{0}” already exists.", r.Name));
        Directory.CreateDirectory(configDir);
        target.ConfigDir = configDir;

        string folder;
        if (!string.IsNullOrEmpty(r.Pool))
        {
            (target.Dataset, var mountPoint) = await CreateDatasetAsync(r.Pool, r.Name, none);
            folder = mountPoint.TrimEnd('/');
        }
        else if (diskFolder is not null)
        {
            if (Directory.Exists(diskFolder)) throw new OperationException(Msg.F("The folder “{0}” already exists.", diskFolder));
            Directory.CreateDirectory(diskFolder);
            folder = target.OwnFolder = diskFolder;
        }
        else folder = configDir;

        // While the files are written and checked, only root can reach them: an archive may hold programs or devices that
        // would give root's rights to whoever runs them.
        await Ok("chmod", ["0700", folder], "Preparing the container folder", none);
        var margin = RestoreMargin;
        var free = FreeSpace(folder);
        if (free - margin < sheet.SizeBytes)
            throw new OperationException(Msg.F("Not enough space: the container needs about {0} MB, {1} MB can be used.",
                sheet.SizeBytes >> 20, Math.Max(0, free - margin) >> 20));

        Step(LxcJobStep.Extracting);
        await ExtractAsync(file, folder, margin, ct);
        Step(LxcJobStep.Checking);
        await CheckRestoredAsync(folder + "/rootfs", sheet.Privileged, ct);
        ct.ThrowIfCancellationRequested();
        await ExposeAsync(folder, configDir, sheet.Privileged);

        var lines = RestoredConfig(ReadDefaultConf(), sheet, r.Name, link, folder + "/rootfs", target.Dataset, NewMac());
        var temp = configDir + "/config.ursanas-new";
        await File.WriteAllTextAsync(temp, string.Join('\n', lines) + "\n", none);
        await Ok("chmod", ["0644", temp], "Preparing the container folder", none);
        File.Move(temp, configDir + "/config");
    }

    async Task ExtractAsync(string file, string folder, long margin, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var full = false;
        // A very small archive can hold far more than it says: the disk is watched while it is written.
        var watch = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (FreeSpace(folder) < margin)
                {
                    full = true;
                    await stop.CancelAsync();
                    return;
                }
                try { await Task.Delay(200, stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        });
        try
        {
            await using var archive = File.OpenRead(file);
            var length = archive.Length;
            await archiver.UnpackAsync(archive, folder, done => Progress(done, length), stop.Token);
        }
        catch (OperationCanceledException) when (full && !ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new OperationException(Msg.F("{0} failed: {1}", "Reading the archive", e.Message)); }
        finally
        {
            await stop.CancelAsync();
            await watch;
        }
        ct.ThrowIfCancellationRequested();
        if (full) throw new OperationException(Msg.F("The restore was stopped: the disk was getting full."));
    }

    /// <summary>
    /// tar keeps the names of the archive inside the destination, but accepts what must not be exposed: a <c>rootfs</c> that is
    /// a link, and, for an unprivileged container, files that have rights on the NAS itself. The root of a privileged container
    /// has those rights anyway: only the user can say whether its archive can be trusted.
    /// </summary>
    async Task CheckRestoredAsync(string rootfs, bool privileged, CancellationToken ct)
    {
        if (!Directory.Exists(rootfs) || new DirectoryInfo(rootfs).LinkTarget is not null)
            throw new OperationException(Msg.F("The archive does not hold the files of a container: nothing was restored."));
        if (privileged) return;

        OperationException Refused(string what) =>
            new(Msg.F("The archive holds what an unprivileged container cannot have ({0}): nothing was restored.", what));
        const int last = IdBase + IdCount - 1;
        var outside = await Ok("find", [rootfs, "(", "-type", "b", "-o", "-uid", "-" + IdBase, "-o", "-uid", "+" + last,
            "-o", "-gid", "-" + IdBase, "-o", "-gid", "+" + last, ")", "-print", "-quit"], "Checking the restored files", ct);
        if (outside.Trim() is { Length: > 0 } path) throw Refused(Inside(rootfs, path));
        // The only device its root can make: the empty one that marks a deleted file in a layered file system (Docker).
        var devices = await Ok("find", [rootfs, "-type", "c", "-exec", "stat", "-c", "%t:%T", "{}", "+"], "Checking the restored files", ct);
        if (devices.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(d => d.Trim() != "0:0")) throw Refused("device");
        var capabilities = await Ok("getcap", ["-n", "-r", rootfs], "Checking the restored files", ct);
        foreach (var line in capabilities.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (!IsContainerCapability(line)) throw Refused(Inside(rootfs, line));
    }

    static string Inside(string rootfs, string text)
    {
        var inside = text.Trim().Replace(rootfs, "", StringComparison.Ordinal);
        return new string(inside.Take(200).Where(c => !char.IsControl(c)).ToArray());
    }

    /// <summary>
    /// A line of <c>getcap -n</c> for a capability that only counts in the user namespace of the containers: it ends with the
    /// root it belongs to. Without it, the capability counts on the NAS itself.
    /// </summary>
    public static bool IsContainerCapability(string line)
    {
        const string mark = " [rootid=";
        var text = line.TrimEnd('\r');
        var at = text.LastIndexOf(mark, StringComparison.Ordinal);
        return at >= 0 && text.EndsWith(']')
            && long.TryParse(text[(at + mark.Length)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id >= IdBase && id < IdBase + IdCount;
    }

    /// <summary>The permissions a new container has, once its files have been checked.</summary>
    async Task ExposeAsync(string folder, string configDir, bool privileged)
    {
        var ct = CancellationToken.None;
        if (folder != configDir)
        {
            await Ok("chmod", ["0755", folder], "Preparing the container folder", ct);
            if (Path.GetFileName(ParentOf(folder)) == Folder) await Ok("chmod", ["0755", ParentOf(folder)], "Preparing the container folder", ct);
        }
        var above = new List<string>();
        for (var d = ParentOf(folder); d.Length > 1 && Path.GetDirectoryName(d) is not null; d = ParentOf(d)) above.Add(d);
        if (above.Count > 0) await Ok("chmod", ["o+x", .. above], "Preparing the container folder", ct);
        // As lxc-create leaves it: the root of an unprivileged container must be able to reach its configuration folder.
        if (!privileged) await Ok("chown", ["0:" + IdBase, configDir], "Preparing the container folder", ct);
        await Ok("chmod", [privileged ? "0770" : "0775", configDir], "Preparing the container folder", ct);
    }

    /// <summary>
    /// The configuration of a restored container: the distribution's default settings, a new network card, and the few values
    /// of the sheet. It does not start with the NAS, and has no NAS folder.
    /// </summary>
    public static IReadOnlyList<string> RestoredConfig(IEnumerable<string> defaults, LxcSheet sheet, string name, string link, string rootfs,
        string? dataset, string mac)
    {
        var lines = new List<string> { "lxc.include = /usr/share/lxc/config/common.conf" };
        if (!sheet.Privileged) lines.Add("lxc.include = /usr/share/lxc/config/userns.conf");
        lines.AddRange(BuildConfig(defaults, link, sheet.Privileged, mac));
        lines.AddRange(["lxc.arch = " + sheet.Arch, "lxc.rootfs.path = dir:" + rootfs, "lxc.uts.name = " + name, LxcParser.ManagedMarker]);
        if (dataset is not null) lines.Add(LxcParser.DatasetMarker + " " + dataset);
        if (sheet.MemoryMb is { } mb)
        {
            lines = LxcParser.Set(lines, LxcParser.MemoryKey, mb.ToString(CultureInfo.InvariantCulture) + "M");
            lines = LxcParser.Set(lines, LxcParser.SwapKey, "0");
        }
        if (sheet.Cpus is { } n)
            lines = LxcParser.Set(lines, LxcParser.CpuKey, (n * 100_000).ToString(CultureInfo.InvariantCulture) + " 100000");
        return lines;
    }

    /// <summary>Removes what a failed or cancelled restore created. What cannot be removed is reported.</summary>
    async Task DiscardAsync(RestoreTarget target)
    {
        var ct = CancellationToken.None;
        var left = new List<string>();
        async Task RemoveAsync(string program, string[] args, string what)
        {
            if ((await run.RunAsync(program, args, ct: ct)).ExitCode != 0) left.Add(what);
        }
        // Never with -r: the dataset did not exist before this restore and holds nothing else.
        if (target.Dataset is not null) await RemoveAsync("zfs", ["destroy", target.Dataset], target.Dataset);
        foreach (var folder in new[] { target.OwnFolder, target.ConfigDir })
        {
            if (folder is null || !Directory.Exists(folder)) continue;
            // rm does not follow links; .NET could fail on names that are not valid text.
            if (Fake) Directory.Delete(folder, true);
            else await RemoveAsync("rm", ["-rf", "--one-file-system", "--", folder], folder);
        }
        if (left.Count > 0) Update(j => j with { Warning = Msg.F("Remove on the NAS what the restore could not delete: {0}", string.Join(", ", left)) });
    }
}
