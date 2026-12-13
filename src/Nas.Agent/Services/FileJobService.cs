using System.Collections.Concurrent;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// Copies (and moves to another location) in the background, one at a time, with progress and cancellation. A location is a share
/// name or, when it contains a slash, the mount point of a disk. A move between locations is a copy followed by the removal of the
/// original: nothing is removed when the copy failed or was cancelled. A copy that does not finish leaves nothing behind, including
/// after a restart of the agent (the partial target is recorded on disk).
/// </summary>
public sealed class FileJobService
{
    const int BufferSize = 1024 * 1024;

    readonly AclService _acl;
    readonly BackupService _backup;
    readonly ILogger<FileJobService> _log;
    readonly string _partialFile;
    readonly ConcurrentDictionary<long, Job> _jobs = new();
    readonly SemaphoreSlim _queue = new(1, 1);

    sealed class Job(FileJobRequest request)
    {
        public FileJobRequest Request { get; } = request;
        public CancellationTokenSource Cts { get; } = new();
        public volatile FileJobState State = FileJobState.Queued;
        public long BytesDone, BytesTotal;
        public int FilesDone, FilesTotal;
        public volatile string? Current, Error;
        public Task Completion = Task.CompletedTask;

        public FileJobStatus Status() => new(Request.Id, State, Interlocked.Read(ref BytesDone), Interlocked.Read(ref BytesTotal),
            FilesDone, FilesTotal, Current, Error);
    }

    sealed record Plan(string Source, string DestDir, string Target);

    public FileJobService(AclService acl, BackupService backup, IConfiguration cfg, ILogger<FileJobService> log, IHostApplicationLifetime life)
    {
        (_acl, _backup, _log) = (acl, backup, log);
        _partialFile = cfg["FileJobs:PartialFile"] ?? "/var/lib/ursanas/filejob-partial";
        RemoveLeftOver();
        life.ApplicationStopping.Register(() => { foreach (var j in _jobs.Values) j.Cts.Cancel(); });
    }

    public IReadOnlyList<FileJobStatus> Statuses() => _jobs.Values.Select(j => j.Status()).OrderBy(s => s.Id).ToList();

    /// <summary>Checks the request, then queues it: what is wrong is reported to the caller right away.</summary>
    public async Task StartAsync(FileJobRequest r, CancellationToken ct = default)
    {
        await PlanAsync(r, ct);
        var job = new Job(r);
        if (_jobs.TryGetValue(r.Id, out var old) && old.Status().Finished) _jobs.TryRemove(r.Id, out _);
        if (!_jobs.TryAdd(r.Id, job)) throw new OperationException(Msg.F("This job is already running."));
        job.Completion = Task.Run(() => RunAsync(job), CancellationToken.None);
    }

    /// <summary>Stops a job that is waiting or copying. Once the copy is complete, it is too late.</summary>
    public void Cancel(long id) { if (_jobs.TryGetValue(id, out var j)) j.Cts.Cancel(); }

    /// <summary>The interface recorded the end of the job: the agent can forget it.</summary>
    public void Acknowledge(long id)
    {
        if (_jobs.TryGetValue(id, out var j) && j.Status().Finished) _jobs.TryRemove(id, out _);
    }

    public Task Completion(long id) => _jobs.TryGetValue(id, out var j) ? j.Completion : Task.CompletedTask;

    async Task<string> RootAsync(string location, CancellationToken ct)
    {
        if (DiskFilesService.IsDisk(location)) return _backup.ValidatePlace(location);
        if (Rules.ValidateShareName(location) is { } e) throw new OperationException(e);
        return await _acl.SharePathAsync(location, ct);
    }

    async Task<Plan> PlanAsync(FileJobRequest r, CancellationToken ct)
    {
        foreach (var p in new[] { r.Path, r.DestParent })
            if (AclRules.ValidateFolderPath(p) is { } e1) throw new OperationException(e1);
        if (AclRules.ValidateNewFolderName(r.NewName) is { } e2) throw new OperationException(e2);
        if (r.Path.Length == 0) throw new OperationException(Msg.F("The share root has no parent folder."));

        var source = AclService.Dir(await RootAsync(r.Location, ct), r.Path, r.IsFile);
        var destDir = AclService.Dir(await RootAsync(r.DestLocation, ct), r.DestParent);
        var target = Path.Combine(destDir, r.NewName);
        if (!r.IsFile && IsInside(target, source)) throw new OperationException(Msg.F("A folder cannot be moved or copied into itself."));
        CheckFree(destDir, r);
        return new Plan(source, destDir, target);
    }

    // Windows clients ignore case: “Docs” and “docs” collide.
    static void CheckFree(string destDir, FileJobRequest r)
    {
        if (new DirectoryInfo(destDir).EnumerateFileSystemInfos().Any(x => string.Equals(x.Name, r.NewName, StringComparison.OrdinalIgnoreCase)))
            throw new OperationException(r.IsFile ? Msg.F("An item named “{0}” already exists.", r.NewName) : Msg.F("A folder named “{0}” already exists.", r.NewName));
    }

    static bool IsInside(string child, string parent) =>
        (Path.GetFullPath(child).Replace('\\', '/') + "/").StartsWith(Path.GetFullPath(parent).Replace('\\', '/').TrimEnd('/') + "/", StringComparison.Ordinal);

    async Task RunAsync(Job job)
    {
        var r = job.Request;
        var what = r.Move ? "Moving the folder" : "Copying the folder";
        var entered = false;
        try
        {
            await _queue.WaitAsync(job.Cts.Token);
            entered = true;
            job.State = FileJobState.Running;
            var plan = await PlanAsync(r, job.Cts.Token); // things may have changed while the job was waiting
            Count(job, plan.Source, job.Cts.Token);
            await CopyAsync(job, plan);

            job.State = FileJobState.Finishing;
            job.Current = null;
            if (!DiskFilesService.IsDisk(r.DestLocation))
                await _acl.ReceiveCopyAsync(r.DestLocation, (r.DestParent.Length == 0 ? "" : r.DestParent + "/") + r.NewName, plan.Target, CancellationToken.None);
            else if (r.ShareRights) await _acl.ShareRightsAsync(plan.Target, CancellationToken.None);
            if (r.Move) { if (r.IsFile) File.Delete(plan.Source); else Directory.Delete(plan.Source, recursive: true); }
            job.State = FileJobState.Completed;
        }
        catch (OperationCanceledException) { job.State = FileJobState.Cancelled; }
        catch (OperationException e) { (job.Error, job.State) = (e.Message, FileJobState.Failed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { (job.Error, job.State) = (Msg.F("{0} failed ({1}): {2}", what, 1, e.Message), FileJobState.Failed); }
        catch (Exception e)
        {
            _log.LogError(e, "File job {Id} failed", r.Id);
            (job.Error, job.State) = (Msg.F("{0} failed ({1}): {2}", what, 1, e.Message), FileJobState.Failed);
        }
        finally { if (entered) _queue.Release(); }
    }

    // Symbolic links are neither counted nor copied: they could lead out of the location.
    static void Count(Job job, string source, CancellationToken ct)
    {
        if (job.Request.IsFile) { job.BytesTotal = new FileInfo(source).Length; job.FilesTotal = 1; return; }
        var stack = new Stack<DirectoryInfo>([new DirectoryInfo(source)]);
        while (stack.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var f in dir.EnumerateFiles())
                if (f.LinkTarget is null) { Interlocked.Add(ref job.BytesTotal, f.Length); job.FilesTotal++; }
            foreach (var d in dir.EnumerateDirectories())
                if (d.LinkTarget is null) stack.Push(d);
        }
    }

    async Task CopyAsync(Job job, Plan plan)
    {
        var buffer = new byte[BufferSize];
        var created = false;
        RecordPartial(plan.Target);
        try
        {
            if (job.Request.IsFile) await CopyFileAsync(job, new FileInfo(plan.Source), plan.Target, buffer, () => created = true);
            else
            {
                Directory.CreateDirectory(plan.Target);
                created = true;
                await CopyFolderAsync(job, new DirectoryInfo(plan.Source), plan.Target, buffer);
            }
        }
        catch
        {
            if (created) TryDelete(plan.Target); // an interrupted copy leaves no piece behind
            throw;
        }
        finally { ForgetPartial(); }
    }

    static async Task CopyFolderAsync(Job job, DirectoryInfo from, string to, byte[] buffer)
    {
        job.Cts.Token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(to);
        foreach (var f in from.EnumerateFiles())
            if (f.LinkTarget is null) await CopyFileAsync(job, f, Path.Combine(to, f.Name), buffer);
        foreach (var d in from.EnumerateDirectories())
            if (d.LinkTarget is null) await CopyFolderAsync(job, d, Path.Combine(to, d.Name), buffer);
    }

    static async Task CopyFileAsync(Job job, FileInfo from, string to, byte[] buffer, Action? created = null)
    {
        var ct = job.Cts.Token;
        job.Current = from.Name;
        await using (var source = new FileStream(from.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, useAsync: true))
        await using (var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, useAsync: true))
        {
            created?.Invoke();
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                Interlocked.Add(ref job.BytesDone, read);
            }
        }
        File.SetLastWriteTimeUtc(to, from.LastWriteTimeUtc);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, File.GetUnixFileMode(from.FullName));
        job.FilesDone++;
    }

    static void TryDelete(string target)
    {
        try
        {
            if (File.Exists(target)) File.Delete(target);
            else if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void RecordPartial(string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_partialFile)!);
            File.WriteAllText(_partialFile, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning(e, "Cannot record the copy in progress"); }
    }

    void ForgetPartial()
    {
        try { File.Delete(_partialFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning(e, "Cannot forget the copy in progress"); }
    }

    /// <summary>The agent stopped in the middle of a copy: remove what was written.</summary>
    void RemoveLeftOver()
    {
        try
        {
            if (!File.Exists(_partialFile)) return;
            var target = File.ReadAllText(_partialFile);
            if (Path.IsPathRooted(target)) TryDelete(target);
            File.Delete(_partialFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning(e, "Cannot remove an interrupted copy"); }
    }
}
