using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent;

public partial class Program
{
    // Une seule opération système à la fois : useradd, smbpasswd et smb.conf ne supportent pas les écritures concurrentes.
    static readonly SemaphoreSlim Gate = new(1, 1);

    static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        await Gate.WaitAsync();
        try { return await action(); }
        catch (OperationException e) { return Results.Problem(e.Message, statusCode: StatusCodes.Status400BadRequest); }
        finally { Gate.Release(); }
    }

    /// <summary>Lecture : pas de verrou (zpool/zfs list sont sûrs en parallèle), mais les échecs restent lisibles côté interface.</summary>
    static async Task<IResult> Read(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (OperationException e) { return Results.Problem(e.Message, statusCode: StatusCodes.Status400BadRequest); }
        catch (System.ComponentModel.Win32Exception) { return Results.Problem("A required program (zpool, zfs…) was not found on this machine.", statusCode: StatusCodes.Status400BadRequest); }
    }

    public static void Main(string[] args)
    {
        // Run by LXC while it starts a container: a short check, not the agent.
        if (args is [LxcCheckCommand.Verb, ..])
        {
            Environment.ExitCode = LxcCheckCommand.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        // Lancé par systemd, le dossier courant est « / » : sans ceci le appsettings.json installé à côté du programme n'est pas lu, et l'hôte
        // parcourt « / » (donc les stockages distants montés sous /srv/remote, ce qui peut bloquer le démarrage). Le dossier du programme est la racine du contenu.
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        var isHost = Path.GetFileNameWithoutExtension(Environment.ProcessPath)?.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ?? true;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = !isHost && !string.IsNullOrEmpty(exeDir) ? exeDir : null,
        });

        var socketPath = builder.Configuration["Agent:SocketPath"];
        if (!string.IsNullOrWhiteSpace(socketPath))
        {
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
        }

        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<ICommandRunner, FakeCommandRunner>();
        else
            builder.Services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<IDiskProvider, FakeDiskProvider>();
        else
            builder.Services.AddSingleton<IDiskProvider, LsblkDiskProvider>();

        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<IStatsProvider, FakeStatsProvider>();
        else
            builder.Services.AddSingleton<IStatsProvider, ProcStatsProvider>();

        builder.Services.AddSingleton<UserService>();
        builder.Services.AddSingleton<ProtocolService>();
        builder.Services.AddSingleton<BackupService>();
        builder.Services.AddSingleton<DiskFilesService>();
        builder.Services.AddSingleton<FileJobService>();
        builder.Services.AddSingleton<DockerService>();
        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<IRegistryClient, FakeRegistryClient>();
        else
            builder.Services.AddSingleton<IRegistryClient>(_ => new RegistryClient());
        builder.Services.AddSingleton<DockerUpdateService>();
        builder.Services.AddSingleton<VmService>();
        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<ILxcImageSource, FakeLxcImageSource>();
        else
            builder.Services.AddSingleton<ILxcImageSource, LxcImageCatalog>();
        if (builder.Configuration["URSANAS_FAKE"] == "1")
            builder.Services.AddSingleton<ILxcArchiver, FakeLxcArchiver>();
        else
            builder.Services.AddSingleton<ILxcArchiver, LxcArchiver>();
        builder.Services.AddSingleton<LxcService>();
        builder.Services.AddHostedService<LxcFirewall>();
        builder.Services.AddSingleton<NetworkService>();
        builder.Services.AddSingleton<NetworkChangeService>();
        builder.Services.AddSingleton<OvsService>();
        builder.Services.AddSingleton<PowerService>();
        builder.Services.AddSingleton<SystemSettingsService>();
        builder.Services.AddSingleton<UpdateService>();
        builder.Services.AddSingleton<DiskService>();
        if (builder.Configuration["URSANAS_FAKE"] == "1")
        {
            builder.Services.AddSingleton<IDriveLookup, FakeDriveLookup>();
            builder.Services.AddSingleton<IOneDriveSignIn, FakeOneDriveSignIn>();
            builder.Services.AddSingleton<IDropboxSignIn, FakeDropboxSignIn>();
        }
        else
        {
            builder.Services.AddSingleton<IDriveLookup, GraphDriveLookup>();
            builder.Services.AddSingleton<IOneDriveSignIn>(sp => new MicrosoftOneDriveSignIn(sp.GetRequiredService<IConfiguration>()));
            builder.Services.AddSingleton<IDropboxSignIn>(sp => new DropboxAppSignIn(sp.GetRequiredService<IConfiguration>()));
        }
        builder.Services.AddSingleton<RemoteService>();
        builder.Services.AddSingleton<ShareService>();
        builder.Services.AddSingleton<GroupService>();
        builder.Services.AddSingleton<AclService>();
        builder.Services.AddSingleton<ZfsService>();
        builder.Services.AddSingleton<SmartService>();
        builder.Services.AddSingleton<ScriptService>();

        var app = builder.Build();

        // Groupes fixes (admins, allusers) : créés s'ils manquent, et les comptes existants rangés dans allusers (mise à jour d'une ancienne version).
        try { app.Services.GetRequiredService<UserService>().EnsureSystemGroupsAsync().GetAwaiter().GetResult(); }
        catch (Exception e) when (e is OperationException or System.ComponentModel.Win32Exception)
        { app.Logger.LogWarning("System groups could not be prepared: {Message}", e.Message); }

        app.Services.GetRequiredService<ScriptService>(); // at startup: removes the script files left behind by an abrupt stop
        // An export or a restore cut by a stop of the agent removes its unfinished files and restarts its container.
        app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<LxcService>().StopJobs());

        app.UseWebSockets();
        app.MapGet("/terminal", (HttpContext ctx, IConfiguration cfg) => TerminalEndpoint.HandleAsync(ctx, cfg));
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/disks", async (IDiskProvider disks, CancellationToken ct) => Results.Ok(await disks.ListAsync(ct)));

        app.MapGet("/disks/filesystems", (DiskService d) => Results.Ok(d.Filesystems()));
        // The volumes: the one list that the folder pickers, the backups and the Volumes window all read.
        app.MapGet("/volumes", async (IDiskProvider disks, BackupService b, ZfsService z, CancellationToken ct) =>
        {
            IReadOnlyList<PoolInfo> pools = [];
            IReadOnlyList<DatasetInfo> datasets = [];
            // ZFS is optional: without it the volumes are the drives only.
            try { pools = await z.ListPoolsAsync(ct); datasets = await z.ListDatasetsAsync(ct); }
            catch (Exception e) when (e is OperationException or System.ComponentModel.Win32Exception) { }
            return Results.Ok(VolumeBuilder.Build(await disks.ListAsync(ct), b.ListTargets(), pools, datasets));
        });
        app.MapPost("/disks/prepare", (PrepareDiskRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.PrepareDiskAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/volumes", (CreateVolumeRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.CreateVolumeAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/volumes/rename", (RenameVolumeRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.RenameVolumeAsync(r, ct); return Results.NoContent(); }));
        app.MapDelete("/volumes", (string mountPoint, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.DeleteVolumeAsync(mountPoint, ct); return Results.NoContent(); }));
        app.MapPost("/disks/partitions", (CreatePartitionRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.CreatePartitionAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/disks/wipe", (WipeDiskRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.WipeDiskAsync(r.Disk, ct); return Results.NoContent(); }));
        app.MapPost("/disks/grow-system", (DiskService d, CancellationToken ct) =>
            Read(async () => { await d.GrowSystemAsync(ct); return Results.NoContent(); }));
        app.MapPost("/partitions/format", (FormatPartitionRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.FormatPartitionAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/partitions/relabel", (RelabelPartitionRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.RelabelPartitionAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/partitions/mount",(MountPartitionRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.MountAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/partitions/unmount", (UnmountRequest r, DiskService d, CancellationToken ct) =>
            Read(async () => { await d.UnmountAsync(r.MountPoint, ct); return Results.NoContent(); }));

        // Stockages distants (SMB, NFS)
        app.MapGet("/remote", (RemoteService s) => Read(() => Task.FromResult(Results.Ok(s.List()))));
        app.MapGet("/remote/types", (RemoteService s, IOneDriveSignIn o, IDropboxSignIn d) =>
            Results.Ok(s.Types() with { OneDriveSignIn = o.Configured, DropboxSignIn = d.Configured }));
        app.MapPost("/remote/oauth/dropbox/start", (IDropboxSignIn d) => Read(() => Task.FromResult(Results.Ok(d.Start()))));
        app.MapPost("/remote/oauth/dropbox/complete", (OAuthCompleteRequest r, IDropboxSignIn d, CancellationToken ct) =>
            Read(async () => Results.Ok(new DeviceCodePoll("done", await d.CompleteAsync(r.Code, r.State, ct)))));
        app.MapPost("/remote/oauth/onedrive/start", (IOneDriveSignIn o, CancellationToken ct) =>
            Read(async () => Results.Ok(await o.StartAsync(ct))));
        app.MapPost("/remote/oauth/onedrive/poll", (DeviceCodePollRequest r, IOneDriveSignIn o, CancellationToken ct) =>
            Read(async () => Results.Ok(await o.PollAsync(r.DeviceCode, ct))));
        app.MapPost("/remote/test", (AddRemoteRequest r, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.TestAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/remote", (AddRemoteRequest r, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.AddAsync(r, ct); return Results.NoContent(); }));
        app.MapPut("/remote/{name}", (string name, AddRemoteRequest r, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.UpdateAsync(r with { Name = name }, ct); return Results.NoContent(); }));
        app.MapPost("/remote/{name}/mount", (string name, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.MountAsync(name, ct); return Results.NoContent(); }));
        app.MapPost("/remote/{name}/unmount", (string name, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.UnmountAsync(name, ct); return Results.NoContent(); }));
        app.MapDelete("/remote/{name}", (string name, RemoteService s, CancellationToken ct) =>
            Read(async () => { await s.RemoveAsync(name, ct); return Results.NoContent(); }));
        app.MapGet("/stats", (IStatsProvider s) => Results.Ok(s.Read()));

        app.MapGet("/users", async (UserService u, CancellationToken ct) => Results.Ok(await u.ListAsync(ct)));
        app.MapPost("/users", (CreateUserRequest r, UserService u, CancellationToken ct) =>
            Guard(async () => { await u.CreateAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/users/verify", (VerifyUserRequest r, UserService u, CancellationToken ct) =>
            Guard(async () => Results.Ok(await u.VerifyAsync(r, ct))));
        app.MapGet("/users/{name}/session", (string name, UserService u, CancellationToken ct) =>
            Guard(async () => Results.Ok(await u.SessionAsync(name, ct))));
        app.MapPut("/users/{name}/admin", (string name, SetAdminRequest r, UserService u, CancellationToken ct) =>
            Guard(async () => { await u.SetAdminAsync(name, r.Admin, ct); return Results.NoContent(); }));
        app.MapPut("/users/{name}/password", (string name, SetPasswordRequest r, UserService u, CancellationToken ct) =>
            Guard(async () => { await u.SetPasswordAsync(name, r.Password, ct); return Results.NoContent(); }));
        app.MapDelete("/users/{name}", (string name, UserService u, CancellationToken ct) =>
            Guard(async () => { await u.DeleteAsync(name, ct); return Results.NoContent(); }));
        app.MapPut("/shares", (ApplySharesRequest r, ShareService s, CancellationToken ct) =>
            Guard(async () => { await s.ApplyAsync(r.Shares, r.Ftp, ct); return Results.NoContent(); }));

        app.MapGet("/network", (NetworkService n, CancellationToken ct) => Read(async () => Results.Ok(await n.SnapshotAsync(ct))));
        app.MapGet("/network/ovs", (OvsService o, CancellationToken ct) => Read(async () => Results.Ok(await o.StatusAsync(ct))));
        app.MapPost("/network/ovs", (OvsRequest r, OvsService o, CancellationToken ct) => Guard(async () => { await o.SetEnabledAsync(r.Enabled, ct); return Results.NoContent(); }));
        app.MapPost("/network/bond", (BondRequest r, NetworkChangeService c, CancellationToken ct) => Guard(async () => { await c.BondAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/network/ovs/uplink", (OvsUplinkRequest r, NetworkChangeService c, CancellationToken ct) => Guard(async () => { await c.UplinkAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/network/edit", (NetEditRequest r, NetworkChangeService c, CancellationToken ct) => Guard(async () => { await c.EditAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/system/shutdown", (PowerService p) => { p.Schedule(false); return Results.NoContent(); });
        app.MapPost("/system/reboot", (PowerService p) => { p.Schedule(true); return Results.NoContent(); });
        app.MapGet("/system/time", (SystemSettingsService s, CancellationToken ct) => Read(async () => Results.Ok(await s.GetTimeAsync(ct))));
        app.MapPut("/system/time", (SetTimeRequest r, SystemSettingsService s, CancellationToken ct) =>
            Guard(async () => { await s.SetTimeAsync(r, ct); return Results.NoContent(); }));
        app.MapGet("/system/ssh", (SystemSettingsService s, CancellationToken ct) => Read(async () => Results.Ok(await s.GetSshAsync(ct))));
        app.MapPut("/system/ssh", (SetSshRequest r, SystemSettingsService s, CancellationToken ct) =>
            Guard(async () => { await s.SetSshAsync(r.Enabled, ct); return Results.NoContent(); }));
        app.MapGet("/system/update", (UpdateService u) => Results.Ok(u.Status()));
        app.MapPut("/system/update/settings", (SetUpdateSettingsRequest r, UpdateService u) => Guard(() => { u.SetSettings(r); return Task.FromResult(Results.NoContent()); }));
        app.MapPost("/system/update/check-app", (UpdateService u, CancellationToken ct) => Read(async () => Results.Ok(await u.CheckAppAsync(ct))));
        app.MapPost("/system/update/check-packages", (UpdateService u, CancellationToken ct) => Read(async () => Results.Ok(await u.CheckPackagesAsync(ct))));
        app.MapPost("/system/update/install-app", (UpdateService u, CancellationToken ct) => Guard(async () => { await u.InstallAppAsync(ct); return Results.NoContent(); }));
        app.MapGet("/system/update/install-status", (UpdateService u) => Results.Ok(u.GetInstallStatus()));
        app.MapGet("/system/update/packages-progress", (UpdateService u) => Results.Ok(u.GetPackageProgress()));
        app.MapPost("/system/update/install-packages", (InstallPackagesRequest r, UpdateService u, CancellationToken ct) =>
            Guard(async () => { await u.InstallPackagesAsync(r, ct); return Results.NoContent(); }));
        app.MapGet("/services",(ProtocolService p, CancellationToken ct) => Read(async () => Results.Ok(await p.ListServicesAsync(ct))));
        app.MapPut("/services/{name}", (string name, SetServiceRequest r, ProtocolService p, CancellationToken ct) =>
            Guard(async () => { await p.SetServiceAsync(name, r.Enabled, ct); return Results.NoContent(); }));

        app.MapGet("/groups", (GroupService g, CancellationToken ct) => Read(async () => Results.Ok(await g.ListAsync(ct))));
        app.MapPost("/groups", (CreateGroupRequest r, GroupService g, CancellationToken ct) =>
            Guard(async () => { await g.CreateAsync(r, ct); return Results.NoContent(); }));
        app.MapPut("/groups/{name}/members", (string name, SetGroupMembersRequest r, GroupService g, CancellationToken ct) =>
            Guard(async () => { await g.SetMembersAsync(name, r.Members, ct); return Results.NoContent(); }));
        app.MapDelete("/groups/{name}", (string name, GroupService g, CancellationToken ct) =>
            Guard(async () => { await g.DeleteAsync(name, ct); return Results.NoContent(); }));

        // Checks a path typed for a container. The fake mode has no NAS folders to look at.
        app.MapGet("/files/info", (string path, IConfiguration cfg) =>
            Results.Ok(cfg["URSANAS_FAKE"] == "1" ? new PathInfo(true, true) : DiskFilesService.Inspect(path)));
        // Un « partage » qui commence par « / » est un disque monté (USB…) : le gestionnaire de fichiers s'en occupe, sans ACL.
        app.MapGet("/acl/folders", (string share, string? path, bool? files, AclService a, DiskFilesService d, CancellationToken ct) =>
            Read(async () => Results.Ok(DiskFilesService.IsDisk(share) ? d.List(share, path ?? "", files == true) : await a.ListFoldersAsync(share, path ?? "", files == true, ct))));
        app.MapPut("/acl/folder", (SetFolderAclRequest r, AclService a, CancellationToken ct) =>
            Guard(async () => { await a.SetFolderAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/acl/folder", (CreateFolderRequest r, AclService a, DiskFilesService d, CancellationToken ct) =>
            Guard(async () => { if (DiskFilesService.IsDisk(r.Share)) d.CreateFolder(r); else await a.CreateFolderAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/acl/folder/move", (MoveFolderRequest r, AclService a, DiskFilesService d, CancellationToken ct) =>
            Guard(async () => { if (DiskFilesService.IsDisk(r.Share)) d.Move(r); else await a.MoveFolderAsync(r, ct); return Results.NoContent(); }));
        // Copies, and moves to another location, run in the background: they do not take the global lock.
        app.MapGet("/filejobs", (FileJobService s) => Results.Ok(s.Statuses()));
        app.MapPost("/filejobs", (FileJobRequest r, FileJobService s, CancellationToken ct) =>
            Read(async () => { await s.StartAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/filejobs/{id:long}/cancel", (long id, FileJobService s) => { s.Cancel(id); return Results.NoContent(); });
        app.MapDelete("/filejobs/{id:long}", (long id, FileJobService s) => { s.Acknowledge(id); return Results.NoContent(); });
        app.MapDelete("/acl/folder", (string share, string path, bool? file, AclService a, DiskFilesService d, CancellationToken ct) =>
            Guard(async () => { if (DiskFilesService.IsDisk(share)) d.Delete(share, path, file == true); else await a.DeleteFolderAsync(share, path, file == true, ct); return Results.NoContent(); }));
        app.MapPost("/acl/reset", (ResetAclRequest r, AclService a, CancellationToken ct) =>
            Guard(async () => { await a.ResetTreeAsync(r.Share, r.Path, ct); return Results.NoContent(); }));

        // Sauvegardes (moteur d'Ursacopy)
        app.MapGet("/backup/targets", (BackupService b) => Read(() => Task.FromResult(Results.Ok(b.ListTargets(includeRemote: true)))));
        app.MapGet("/backup/disk", (string dir, string? id, BackupService b) => Read(() => Task.FromResult(Results.Ok(b.CheckDisk(dir, id)))));
        app.MapPost("/backup/disk/init", (InitDiskRequest r, BackupService b) =>
            Read(() => Task.FromResult(Results.Ok(new InitDiskResult(b.InitDisk(r.TargetDir))))));
        app.MapGet("/backup/runs", (BackupService b) => Results.Ok(b.Statuses()));
        app.MapPost("/backup/runs", (BackupJobDef job, BackupService b) =>
            Read(() => { b.Start(job); return Task.FromResult(Results.NoContent()); }));
        app.MapPost("/backup/runs/{id:int}/cancel", (int id, BackupService b) => { b.Cancel(id); return Results.NoContent(); });
        app.MapDelete("/backup/runs/{id:int}", (int id, BackupService b) => { b.Acknowledge(id); return Results.NoContent(); });

        // Scheduled task scripts (no global lock: a script can run for hours)
        app.MapGet("/scripts/runs", (ScriptService s) => Results.Ok(s.Statuses()));
        app.MapPost("/scripts/runs", (ScriptRunRequest r, ScriptService s, CancellationToken ct) =>
            Read(async () => { await s.StartAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/scripts/runs/{id}/cancel", (string id, ScriptService s) => { s.Cancel(id); return Results.NoContent(); });
        app.MapDelete("/scripts/runs/{id}", (string id, ScriptService s) => { s.Acknowledge(id); return Results.NoContent(); });

        // Docker : chaque opération qui modifie quelque chose passe par le verrou propre à DockerService (un téléchargement peut être long).
        app.MapGet("/docker/status", async (DockerService d, CancellationToken ct) => Results.Ok(await d.StatusAsync(ct)));
        app.MapGet("/docker/containers", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.ContainersDetailedAsync(ct))));
        app.MapGet("/docker/stats", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.StatsAsync(ct))));
        app.MapGet("/docker/containers/{id}/logs", (string id, int? tail, DockerService d, CancellationToken ct) =>
            Read(async () => Results.Text(await d.LogsAsync(id, tail ?? 200, ct))));
        app.MapPost("/docker/containers/{id}/{action}", (string id, string action, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.ContainerActionAsync(id, action, ct); return Results.NoContent(); }));
        app.MapGet("/docker/containers/{id}/settings", (string id, DockerService d, CancellationToken ct) =>
            Read(async () => Results.Ok(await d.SettingsAsync(id, ct))));
        app.MapPut("/docker/containers/{id}", (string id, RunContainerRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.UpdateContainerAsync(id, r, ct); return Results.NoContent(); }));
        app.MapPost("/docker/containers", (RunContainerRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.RunContainerAsync(r, ct); return Results.NoContent(); }));
        app.MapGet("/docker/updates", (DockerUpdateService u, CancellationToken ct) => Read(async () => Results.Ok(await u.ReportAsync(ct))));
        app.MapPost("/docker/updates/check", (DockerUpdateService u, CancellationToken ct) => Read(async () => Results.Ok(await u.CheckAsync(ct))));
        app.MapPost("/docker/containers/{id}/update-image", (string id, DockerService d, CancellationToken ct) =>
            Read(async () => Results.Ok(new ContainerUpdateResult(await d.UpdateContainerImageAsync(id, ct)))));
        app.MapPost("/docker/images/remove-replaced", (ReplacedImagesRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => Results.Ok(new RemovedImagesResult(await d.RemoveReplacedImagesAsync(r.Ids, ct)))));
        app.MapGet("/docker/images", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.ImagesAsync(ct))));
        app.MapPost("/docker/images/pull", (PullImageRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.PullImageAsync(r.Image, ct); return Results.NoContent(); }));
        app.MapPost("/docker/images/prune", (DockerService d, CancellationToken ct) => Read(async () => Results.Text(await d.PruneImagesAsync(ct))));
        app.MapDelete("/docker/images", (string id, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.RemoveImageAsync(id, ct); return Results.NoContent(); }));
        app.MapGet("/docker/volumes", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.VolumesAsync(ct))));
        app.MapPost("/docker/volumes", (DockerNameRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.CreateVolumeAsync(r.Name, ct); return Results.NoContent(); }));
        app.MapDelete("/docker/volumes", (string name, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.RemoveVolumeAsync(name, ct); return Results.NoContent(); }));
        app.MapGet("/docker/networks", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.NetworksAsync(ct))));
        app.MapPost("/docker/networks", (CreateNetworkRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.CreateNetworkAsync(r, ct); return Results.NoContent(); }));
        app.MapPost("/docker/service", (DockerServiceRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.ServiceAsync(r.Action, ct); return Results.NoContent(); }));
        app.MapDelete("/docker/networks", (string name, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.RemoveNetworkAsync(name, ct); return Results.NoContent(); }));
        app.MapGet("/docker/stacks", (DockerService d, CancellationToken ct) => Read(async () => Results.Ok(await d.StacksAsync(ct))));
        app.MapGet("/docker/stacks/{name}", (string name, DockerService d) => Read(() => Task.FromResult(Results.Ok(d.ReadStack(name)))));
        app.MapPost("/docker/stacks/validate", (ValidateStackRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => Results.Ok(await d.ValidateStackAsync(r.Name, r.Content, r.Env, ct))));
        app.MapPut("/docker/stacks/{name}",(string name, SaveStackRequest r, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.SaveStackAsync(name, r.Content, r.Env, ct); return Results.NoContent(); }));
        app.MapPost("/docker/stacks/{name}/{action}", (string name, string action, DockerService d, CancellationToken ct) =>
            Read(async () => { await d.StackActionAsync(name, action, ct); return Results.NoContent(); }));
        // Machines virtuelles (libvirt)
        app.MapGet("/vm/status", async (VmService v, CancellationToken ct) => Results.Ok(await v.StatusAsync(ct)));
        app.MapGet("/vm/machines", (VmService v, CancellationToken ct) => Read(async () => Results.Ok(await v.ListAsync(ct))));
        app.MapPost("/vm/machines", (CreateVmRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.CreateAsync(r, ct); return Results.NoContent(); }));
        app.MapGet("/vm/isos", (string? shares, VmService v, CancellationToken ct) =>
            Read(async () => Results.Ok(await v.IsosAsync((shares ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), ct))));
        app.MapGet("/vm/machines/{name}/config", (string name, VmService v, CancellationToken ct) => Read(async () => Results.Ok(await v.ConfigAsync(name, ct))));
        app.MapPut("/vm/machines/{name}/config", (string name, VmSettings s, VmService v, CancellationToken ct) =>
            Read(async () => { await v.SaveSettingsAsync(name, s, ct); return Results.NoContent(); }));
        app.MapPost("/vm/machines/{name}/disks", (string name, AddVmDiskRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.AddDiskAsync(name, r, ct); return Results.NoContent(); }));
        app.MapDelete("/vm/machines/{name}/disks", (string name, string target, bool? deleteFile, VmService v, CancellationToken ct) =>
            Read(async () => { await v.RemoveDiskAsync(name, target, deleteFile == true, ct); return Results.NoContent(); }));
        app.MapPost("/vm/machines/{name}/disks/resize", (string name, ResizeVmDiskRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.ResizeDiskAsync(name, r, ct); return Results.NoContent(); }));
        app.MapPost("/vm/machines/{name}/disks/file", (string name, SetVmDiskFileRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.SetDiskFileAsync(name, r, ct); return Results.NoContent(); }));
        app.MapPut("/vm/machines/{name}/cdrom", (string name, SetVmCdromRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.SetCdromAsync(name, r, ct); return Results.NoContent(); }));
        app.MapPost("/vm/machines/{name}/nics", (string name, AddVmNicRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.AddNicAsync(name, r, ct); return Results.NoContent(); }));
        app.MapPut("/vm/machines/{name}/nics", (string name, UpdateVmNicRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.UpdateNicAsync(name, r, ct); return Results.NoContent(); }));
        app.MapDelete("/vm/machines/{name}/nics", (string name, string mac, VmService v, CancellationToken ct) =>
            Read(async () => { await v.RemoveNicAsync(name, mac, ct); return Results.NoContent(); }));
        app.MapGet("/vm/machines/{name}/snapshots", (string name, VmService v, CancellationToken ct) => Read(async () => Results.Ok(await v.SnapshotsAsync(name, ct))));
        app.MapPost("/vm/machines/{name}/snapshots", (string name, CreateVmSnapshotRequest r, VmService v, CancellationToken ct) =>
            Read(async () => { await v.CreateSnapshotAsync(name, r, ct); return Results.NoContent(); }));
        app.MapPost("/vm/machines/{name}/snapshots/{snapshot}/{action}", (string name, string snapshot, string action, VmService v, CancellationToken ct) =>
            Read(async () => { await v.SnapshotActionAsync(name, snapshot, action, ct); return Results.NoContent(); }));
        app.MapGet("/vm/machines/{name}/vnc", (string name, VmService v, CancellationToken ct) =>
            Read(async () => Results.Ok(new VmPort(await v.VncPortAsync(name, ct)))));
        app.MapPost("/vm/machines/{name}/{action}", (string name, string action, VmService v, CancellationToken ct) =>
            Read(async () => { await v.ActionAsync(name, action, ct); return Results.NoContent(); }));
        // LXC containers: LxcService has its own lock for creations and deletions (a creation downloads an image).
        app.MapGet("/lxc/status", (LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.StatusAsync(ct))));
        app.MapGet("/lxc/containers", (LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.ListAsync(ct))));
        app.MapGet("/lxc/stats", (LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.StatsAsync(ct))));
        app.MapPost("/lxc/containers", (CreateLxcRequest r, LxcService l) =>
            Read(async () => { await l.CreateAsync(r); return Results.NoContent(); }));
        app.MapGet("/lxc/images", (LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.ImagesAsync(ct))));
        app.MapGet("/lxc/cached-images", (LxcService l) => Read(() => Task.FromResult(Results.Ok(l.CachedImages()))));
        app.MapPost("/lxc/cached-images", (LxcImageRequest r, LxcService l) =>
            Read(async () => { await l.DownloadImageAsync(r); return Results.NoContent(); }));
        app.MapDelete("/lxc/cached-images", (string distribution, string release, bool privileged, LxcService l) =>
            Read(async () => { await l.DeleteImageAsync(distribution, release, privileged); return Results.NoContent(); }));
        app.MapDelete("/lxc/cached-images/all", (LxcService l) =>
            Read(async () => { await l.DeleteAllImagesAsync(); return Results.NoContent(); }));
        app.MapGet("/lxc/containers/{name}", (string name, LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.DetailAsync(name, ct))));
        app.MapPut("/lxc/containers/{name}/settings", (string name, LxcSettings s, LxcService l) =>
            Read(async () => { await l.SaveSettingsAsync(name, s); return Results.NoContent(); }));
        // "bridge" empty: the private network.
        app.MapGet("/lxc/network", (string? bridge, LxcService l, CancellationToken ct) => Read(async () => await l.NetworkOfAsync(bridge ?? "", ct) is { } n ? Results.Ok(n) : Results.NoContent()));
        app.MapGet("/lxc/containers/{name}/ip",(string name, LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.IpAsync(name, ct))));
        app.MapPut("/lxc/containers/{name}/ip", (string name, SetLxcIpRequest r, LxcService l) =>
            Read(async () => { await l.SetIpAsync(name, r); return Results.NoContent(); }));
        app.MapGet("/lxc/containers/{name}/snapshots", (string name, LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.SnapshotsAsync(name, ct))));
        app.MapPost("/lxc/containers/{name}/snapshots", (string name, CreateLxcSnapshotRequest r, LxcService l) =>
            Read(async () => { await l.CreateSnapshotAsync(name, r.Name); return Results.NoContent(); }));
        app.MapPost("/lxc/containers/{name}/snapshots/{snapshot}/restore", (string name, string snapshot, RestoreLxcSnapshotRequest r, LxcService l) =>
            Read(async () => { await l.RestoreSnapshotAsync(name, snapshot, r.Newer ?? []); return Results.NoContent(); }));
        app.MapDelete("/lxc/containers/{name}/snapshots/{snapshot}", (string name, string snapshot, LxcService l) =>
            Read(async () => { await l.DeleteSnapshotAsync(name, snapshot); return Results.NoContent(); }));
        app.MapGet("/lxc/containers/{name}/folders", (string name, LxcService l, CancellationToken ct) => Read(async () => Results.Ok(await l.FoldersAsync(name, ct))));
        app.MapPost("/lxc/containers/{name}/folders", (string name, AddLxcFolderRequest r, LxcService l) =>
            Read(async () => { await l.AddFolderAsync(name, r); return Results.NoContent(); }));
        app.MapPut("/lxc/containers/{name}/folders", (string name, string target, AddLxcFolderRequest r, LxcService l) =>
            Read(async () => { await l.UpdateFolderAsync(name, target, r); return Results.NoContent(); }));
        app.MapDelete("/lxc/containers/{name}/folders", (string name, string target, LxcService l) =>
            Read(async () => { await l.RemoveFolderAsync(name, target); return Results.NoContent(); }));
        // Export and restore run in the background: their progress is read from /lxc/jobs.
        app.MapPost("/lxc/containers/{name}/export", (string name, ExportLxcRequest r, LxcService l) =>
            Read(async () => { await l.ExportAsync(name, r); return Results.NoContent(); }));
        app.MapGet("/lxc/archive", (string place, string path, string file, LxcService l, CancellationToken ct) =>
            Read(async () => Results.Ok(await l.ArchiveAsync(place, path, file, ct))));
        app.MapPost("/lxc/restore", (RestoreLxcRequest r, LxcService l) =>
            Read(async () => { await l.RestoreAsync(r); return Results.NoContent(); }));
        app.MapGet("/lxc/jobs", (LxcService l) => Results.Ok(l.Jobs()));
        app.MapGet("/lxc/jobs/{id}", (string id, LxcService l) => l.JobById(id) is { } job ? Results.Ok(job) : Results.NotFound());
        app.MapPost("/lxc/jobs/{id}/cancel", (string id, LxcService l) => { l.CancelJob(id); return Results.NoContent(); });
        app.MapDelete("/lxc/jobs/{id}", (string id, LxcService l) => { l.DismissJob(id); return Results.NoContent(); });
        app.MapPost("/lxc/containers/{name}/{action}",(string name, string action, LxcService l, CancellationToken ct) =>
            Read(async () => { await l.ActionAsync(name, action, ct); return Results.NoContent(); }));
        app.MapGet("/docker/containers/{name}/terminal", (string name, HttpContext ctx, IConfiguration cfg) =>
            TerminalEndpoint.HandleDockerAsync(name, ctx, cfg));
        app.MapGet("/lxc/containers/{name}/terminal", (string name, HttpContext ctx, IConfiguration cfg) =>
            TerminalEndpoint.HandleContainerAsync(name, ctx, cfg));
        // Chemin réel d'un partage, pour proposer un dossier du NAS comme volume.
        app.MapGet("/shares/{name}/path", (string name, AclService a, CancellationToken ct) =>
            Read(async () => Results.Ok(new ShareRoot(name, await a.SharePathAsync(name, ct)))));

        app.MapGet("/smart",(SmartService s, CancellationToken ct) => Read(async () => Results.Ok(await s.ListAsync(ct))));
        app.MapGet("/smart/selftests", (HttpRequest request, SmartService s, CancellationToken ct) =>
            Read(async () => Results.Ok(await s.ListSelfTestsAsync(request.Query["serial"].OfType<string>().ToList(), ct))));
        app.MapPost("/smart/selftests", (SelfTestRequest r, SmartService s, CancellationToken ct) =>
            Guard(async () => { await s.StartSelfTestAsync(r, ct); return Results.NoContent(); }));
        app.MapGet("/zfs/trim", (ZfsService z, CancellationToken ct) => Read(async () => Results.Ok(await z.ListTrimAsync(ct))));
        app.MapPost("/zfs/pools/{name}/trim", (string name, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.TrimAsync(name, ct); return Results.NoContent(); }));

        app.MapGet("/zfs/pools",(ZfsService z, CancellationToken ct) => Read(async () => Results.Ok(await z.ListPoolsAsync(ct))));
        app.MapPost("/zfs/pools", (CreatePoolRequest r, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.CreatePoolAsync(r, ct); return Results.NoContent(); }));
        app.MapDelete("/zfs/pools/{name}", (string name, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.DestroyPoolAsync(name, ct); return Results.NoContent(); }));
        app.MapPost("/zfs/pools/{name}/scrub", (string name, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.ScrubAsync(name, ct); return Results.NoContent(); }));

        app.MapGet("/zfs/datasets", (ZfsService z, CancellationToken ct) => Read(async () => Results.Ok(await z.ListDatasetsAsync(ct))));
        app.MapPost("/zfs/datasets", (CreateDatasetRequest r, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.CreateDatasetAsync(r.Name, ct); return Results.NoContent(); }));
        app.MapDelete("/zfs/datasets", (string name, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.DestroyDatasetAsync(name, ct); return Results.NoContent(); }));

        app.MapGet("/zfs/snapshots", (ZfsService z, CancellationToken ct) => Read(async () => Results.Ok(await z.ListSnapshotsAsync(ct))));
        app.MapPost("/zfs/snapshots", (CreateSnapshotRequest r, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.CreateSnapshotAsync(r, ct); return Results.NoContent(); }));
        app.MapDelete("/zfs/snapshots", (string name, ZfsService z, CancellationToken ct) =>
            Guard(async () => { await z.DestroySnapshotAsync(name, ct); return Results.NoContent(); }));

        // Les montages FTP ne survivent pas à un redémarrage : on remonte ceux qui sont enregistrés.
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (OperatingSystem.IsWindows()) return;
            _ = Task.Run(async () =>
            {
                try { await app.Services.GetRequiredService<NetworkChangeService>().RestoreOnStartupAsync(); }
                catch (Exception e) { app.Logger.LogWarning(e, "Restoring a pending network change failed."); }
                try { await app.Services.GetRequiredService<NetworkChangeService>().RepairBridgePortsAsync(); }
                catch (Exception e) { app.Logger.LogWarning(e, "Repairing the ports of the network bridges failed."); }
            });
            _ = Task.Run(async () =>
            {
                await Gate.WaitAsync();
                try { await app.Services.GetRequiredService<ProtocolService>().RestoreBindsAsync(); }
                catch (Exception e) { app.Logger.LogWarning(e, "Restoring the FTP mounts failed."); }
                finally { Gate.Release(); }
            });
        });

        // Le socket n'est accessible qu'au propriétaire et au groupe (le groupe est celui de l'unité systemd).
        if (!string.IsNullOrWhiteSpace(socketPath))
        {
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                if (OperatingSystem.IsWindows()) return;
                File.SetUnixFileMode(socketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
            });
        }

        app.Run();
    }
}
