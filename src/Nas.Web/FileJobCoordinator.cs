using Nas.Contracts;
using Nas.Web.Data;

namespace Nas.Web;

/// <summary>
/// The background copies and moves of the File Manager: the agent runs them, this records them and, when one ends, applies the
/// permissions of the destination and writes the audit entry, even if nobody is watching. No dependency on the signed-in user
/// (the monitor uses it too): who asked is kept with the job.
/// </summary>
public class FileJobCoordinator(AgentClient agent, Repo repo, FileJobRepo jobs)
{
    // Static: a page and the monitor must not record the same end twice, nor read a job that is being started.
    static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task StartAsync(FileJobRow job)
    {
        NasOperations.CheckFolderArgs(job.Location, job.Path, job.DestParent, job.NewName);
        if (!NasOperations.IsDisk(job.DestLocation) && Rules.ValidateShareName(job.DestLocation) is { } e) throw new AgentException(e);
        var places = await FolderShares.LoadAsync(agent, repo); // refuses, before anything is written, what could not be completed
        var destPath = DestPath(job);
        if (job.Move) places.CheckMove(job.Location, job.Path, job.DestLocation, destPath);
        var shareRights = places.EndsInShare(job.Move, job.Location, job.Path, job.DestLocation, destPath);

        await Gate.WaitAsync();
        try
        {
            // What clients would write in a shared folder during the move would be deleted with it: its shares become read-only.
            job.LockedShares = job.Move && !job.IsFile ? string.Join('\n', places.SharesOf(job.Location, job.Path)) : "";
            job.CreatedUtc = DateTime.UtcNow;
            job.Id = await jobs.AddAsync(job);
            try
            {
                if (job.LockedShares.Length > 0) await ApplySharesAsync(); // before the first file is read
                await agent.StartFileJobAsync(new FileJobRequest(job.Id, job.Move, job.Location, job.Path, job.DestLocation, job.DestParent, job.NewName, job.IsFile, shareRights));
            }
            catch
            {
                await jobs.DeleteAsync(job.Id);
                if (job.LockedShares.Length > 0)
                    try { await ApplySharesAsync(); }
                    catch (Exception x) when (x is AgentException or HttpRequestException) { } // the first error is the one to report
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    public Task CancelAsync(long id) => agent.CancelFileJobAsync(id);

    /// <summary>Removes a finished job from the list.</summary>
    public async Task DismissAsync(long id)
    {
        if ((await jobs.GetOpenAsync()).All(j => j.Id != id)) await jobs.DeleteAsync(id);
    }

    /// <summary>Records the jobs the agent has finished, and marks “Interrupted” those it lost (it restarted in the middle).</summary>
    public async Task SyncAsync()
    {
        await Gate.WaitAsync();
        try
        {
            var open = await jobs.GetOpenAsync();
            if (open.Count == 0) return;
            var statuses = (await agent.GetFileJobsAsync()).ToDictionary(s => s.Id);
            foreach (var job in open)
            {
                if (!statuses.TryGetValue(job.Id, out var s)) { await EndAsync(job, "Interrupted", null); continue; }
                if (!s.Finished) continue;
                await FinishAsync(job, s);
                await agent.AcknowledgeFileJobAsync(job.Id);
            }
            await jobs.PruneAsync();
        }
        finally { Gate.Release(); }
    }

    async Task FinishAsync(FileJobRow job, FileJobStatus s)
    {
        var newPath = DestPath(job);
        var detail = $"{job.Location}/{job.Path} → {job.DestLocation}/{newPath}";
        var status = s.State.ToString();
        var message = s.Error;
        if (s.State == FileJobState.Completed)
        {
            try { await ApplyPermissionsAsync(job, newPath); }
            catch (AgentException e) { (status, message) = ("Failed", e.Message); }
        }
        var action = status != "Completed" ? (job.Move ? "Folder move not completed" : "Folder copy not completed")
            : job.Move ? "Folder moved" : "Folder copied";
        await repo.AuditAsync(job.Actor, action, detail);
        await EndAsync(job, status, message);
    }

    /// <summary>Records the end of a job, then gives back write access to the shares it had locked.</summary>
    async Task EndAsync(FileJobRow job, string status, string? message)
    {
        await jobs.FinishAsync(job.Id, status, message); // first: a job that is over locks nothing
        if (job.LockedShares.Length == 0) return;
        try { await ApplySharesAsync(); }
        catch (Exception e) when (e is AgentException or HttpRequestException) { await jobs.FinishAsync(job.Id, "Failed", e.Message); }
    }

    async Task ApplySharesAsync()
    {
        await NasOperations.Gate.WaitAsync();
        try { await agent.ApplySharesAsync(await repo.GetSharesAsync(), await repo.GetFtpSettingsAsync()); }
        finally { NasOperations.Gate.Release(); }
    }

    static string DestPath(FileJobRow job) => job.DestParent.Length == 0 ? job.NewName : job.DestParent + "/" + job.NewName;

    /// <summary>The rights of the destination and, for a shared folder that moved, the shares that follow it.</summary>
    async Task ApplyPermissionsAsync(FileJobRow job, string newPath)
    {
        await NasOperations.Gate.WaitAsync(); // the shares and folder rules in the database are shared with the other operations
        try
        {
            var places = await FolderShares.LoadAsync(agent, repo);
            if (!job.Move) await places.AfterCopyAsync(job.Location, job.Path, job.DestLocation, newPath, job.IsFile);
            else foreach (var name in await places.AfterMoveAsync(job.Location, job.Path, job.DestLocation, newPath, job.IsFile, copied: true))
                await repo.AuditAsync(job.Actor, "Share modified", name);
        }
        finally { NasOperations.Gate.Release(); }
    }
}

/// <summary>Records the end of the background copies soon after they end.</summary>
public sealed class FileJobMonitor(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<FileJobMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(cfg.GetValue("FileJobs:IntervalSeconds", 2)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<FileJobCoordinator>().SyncAsync();
                }
                catch (Exception e) when (e is AgentException or HttpRequestException) { log.LogDebug(e, "File job check skipped (agent unreachable)"); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "File job check failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
