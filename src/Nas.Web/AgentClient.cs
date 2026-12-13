using System.Text.Json;
using Nas.Contracts;

namespace Nas.Web;

/// <summary>Refus ou échec renvoyé par l'agent ; le message est destiné à l'utilisateur.</summary>
public sealed class AgentException(string message) : Exception(message);

/// <summary>Appels vers l'agent privilégié (socket Unix). Aucun accès direct au système depuis l'interface.</summary>
public class AgentClient(HttpClient http)
{
    public async Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<DiskInfo>>("disks", ct) ?? [];

    public async Task<IReadOnlyList<string>> GetFilesystemsAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("disks/filesystems", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<FsOptions>(ct))?.Available ?? [];
    }

    public async Task PrepareDiskAsync(PrepareDiskRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("disks/prepare", req, ct), ct);

    public async Task CreateVolumeAsync(CreateVolumeRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("volumes", req, ct), ct);

    public async Task RenameVolumeAsync(RenameVolumeRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("volumes/rename", req, ct), ct);

    public async Task DeleteVolumeAsync(string mountPoint, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"volumes?mountPoint={Uri.EscapeDataString(mountPoint)}", ct), ct);

    public async Task CreatePartitionAsync(CreatePartitionRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("disks/partitions", req, ct), ct);

    public async Task WipeDiskAsync(WipeDiskRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("disks/wipe", req, ct), ct);

    public async Task GrowSystemDiskAsync(CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync("disks/grow-system", null, ct), ct);

    public async Task FormatPartitionAsync(FormatPartitionRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("partitions/format", req, ct), ct);

    public async Task RelabelPartitionAsync(RelabelPartitionRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("partitions/relabel", req, ct), ct);

    public async Task MountPartitionAsync(MountPartitionRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("partitions/mount", req, ct), ct);

    public async Task UnmountPartitionAsync(UnmountRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("partitions/unmount", req, ct), ct);

    // ---- Stockages distants
    public Task<IReadOnlyList<RemoteStorage>> GetRemotesAsync(CancellationToken ct = default) => GetListAsync<RemoteStorage>("remote", ct);

    public async Task<DeviceCodeStart> StartOneDriveSignInAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("remote/oauth/onedrive/start", null, ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<DeviceCodeStart>(ct))!;
    }

    public async Task<DeviceCodePoll> PollOneDriveSignInAsync(string deviceCode, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("remote/oauth/onedrive/poll", new DeviceCodePollRequest(deviceCode), ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<DeviceCodePoll>(ct))!;
    }

    public async Task<OAuthStart> StartDropboxSignInAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("remote/oauth/dropbox/start", null, ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<OAuthStart>(ct))!;
    }

    public async Task<string> CompleteDropboxSignInAsync(string code, string state, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("remote/oauth/dropbox/complete", new OAuthCompleteRequest(code, state), ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<DeviceCodePoll>(ct))?.Token ?? "";
    }

    public async Task<RemoteTypes> GetRemoteTypesFullAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("remote/types", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<RemoteTypes>(ct)) ?? new RemoteTypes([]);
    }

    public async Task<IReadOnlyList<string>> GetRemoteTypesAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("remote/types", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<RemoteTypes>(ct))?.Available ?? [];
    }

    public async Task TestRemoteAsync(AddRemoteRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("remote/test", req, ct), ct);

    public async Task AddRemoteAsync(AddRemoteRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("remote", req, ct), ct);

    public async Task UpdateRemoteAsync(AddRemoteRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"remote/{Uri.EscapeDataString(req.Name)}", req, ct), ct);

    public async Task MountRemoteAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"remote/{Uri.EscapeDataString(name)}/mount", null, ct), ct);

    public async Task UnmountRemoteAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"remote/{Uri.EscapeDataString(name)}/unmount", null, ct), ct);

    public async Task DeleteRemoteAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"remote/{Uri.EscapeDataString(name)}", ct), ct);

    public async Task<IReadOnlyList<NasUser>> GetUsersAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<NasUser>>("users", ct) ?? [];

    public async Task CreateUserAsync(CreateUserRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("users", req, ct), ct);

    /// <summary>Vérifie le mot de passe contre le compte Samba ; <c>Valid</c> est faux si le compte ou le mot de passe est inconnu.</summary>
    public async Task<UserSession> VerifyUserAsync(string name, string password, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("users/verify", new VerifyUserRequest(name, password), ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<UserSession>(ct))!;
    }

    public async Task<UserSession> GetUserSessionAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"users/{Uri.EscapeDataString(name)}/session", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<UserSession>(ct))!;
    }

    public async Task SetUserAdminAsync(string name, bool admin, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"users/{Uri.EscapeDataString(name)}/admin", new SetAdminRequest(admin), ct), ct);

    public async Task SetPasswordAsync(string name, string password, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"users/{Uri.EscapeDataString(name)}/password", new SetPasswordRequest(password), ct), ct);

    public async Task DeleteUserAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"users/{Uri.EscapeDataString(name)}", ct), ct);

    public async Task ApplySharesAsync(IReadOnlyList<ShareDef> shares, FtpSettings? ftp = null, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync("shares", new ApplySharesRequest(shares, ftp), ct), ct);

    public Task<IReadOnlyList<ServiceInfo>> GetServicesAsync(CancellationToken ct = default) => GetListAsync<ServiceInfo>("services", ct);

    public async Task SetServiceAsync(string name, bool enabled, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"services/{Uri.EscapeDataString(name)}", new SetServiceRequest(enabled), ct), ct);

    // ---- Sauvegardes
    public Task<IReadOnlyList<BackupTarget>> GetBackupTargetsAsync(CancellationToken ct = default) => GetListAsync<BackupTarget>("backup/targets", ct);
    public Task<IReadOnlyList<VolumeInfo>> GetVolumesAsync(CancellationToken ct = default) => GetListAsync<VolumeInfo>("volumes", ct);

    /// <summary>
    /// The places to browse and to back up, from the volumes: each drive and the root of each ZFS pool (the other datasets are inside
    /// their pool). Remote storage is not part of it.
    /// </summary>
    public async Task<IReadOnlyList<BackupTarget>> GetDriveRootsAsync(CancellationToken ct = default) => AsTargets(await GetVolumesAsync(ct));

    /// <summary>The volumes as places to browse, by name.</summary>
    public static IReadOnlyList<BackupTarget> AsTargets(IEnumerable<VolumeInfo> volumes) =>
        volumes.Select(v => new BackupTarget(v.MountPoint, v.Devices.FirstOrDefault(), v.FileSystem, v.TotalBytes, v.FreeBytes, null, false, v.Name))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<BackupDiskStatus> CheckBackupDiskAsync(string dir, string? id, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"backup/disk?dir={Uri.EscapeDataString(dir)}&id={Uri.EscapeDataString(id ?? "")}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<BackupDiskStatus>(ct) ?? new(BackupDiskState.Missing, 0, 0);
    }

    public async Task<string> InitBackupDiskAsync(string dir, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("backup/disk/init", new InitDiskRequest(dir), ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<InitDiskResult>(ct))?.TargetId ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public Task<IReadOnlyList<BackupRunStatus>> GetBackupRunsAsync(CancellationToken ct = default) => GetListAsync<BackupRunStatus>("backup/runs", ct);

    public async Task StartBackupAsync(BackupJobDef job, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("backup/runs", job, ct), ct);

    public async Task CancelBackupAsync(int jobId, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"backup/runs/{jobId}/cancel", null, ct), ct);

    public async Task AcknowledgeBackupAsync(int jobId, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"backup/runs/{jobId}", ct), ct);

    // ---- Groupes et permissions avancées
    public Task<IReadOnlyList<NasGroup>> GetGroupsAsync(CancellationToken ct = default) => GetListAsync<NasGroup>("groups", ct);

    public async Task CreateGroupAsync(CreateGroupRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("groups", req, ct), ct);

    public async Task SetGroupMembersAsync(string name, IReadOnlyList<string> members, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"groups/{Uri.EscapeDataString(name)}/members", new SetGroupMembersRequest(members), ct), ct);

    public async Task DeleteGroupAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"groups/{Uri.EscapeDataString(name)}", ct), ct);

    public async Task<FolderListing> GetFoldersAsync(string share, string path, bool files = false, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"acl/folders?share={Uri.EscapeDataString(share)}&path={Uri.EscapeDataString(path)}&files={(files ? "true" : "false")}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<FolderListing>(ct) ?? new FolderListing(path, []);
    }

    public async Task SetFolderAclAsync(SetFolderAclRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync("acl/folder", req, ct), ct);

    public async Task CreateFolderAsync(CreateFolderRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("acl/folder", req, ct), ct);

    public async Task ResetAclAsync(string share, string path = "", CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("acl/reset", new ResetAclRequest(share, path), ct), ct);

    public async Task MoveFolderAsync(MoveFolderRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("acl/folder/move", req, ct), ct);

    public async Task StartFileJobAsync(FileJobRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("filejobs", req, ct), ct);

    public Task<IReadOnlyList<FileJobStatus>> GetFileJobsAsync(CancellationToken ct = default) => GetListAsync<FileJobStatus>("filejobs", ct);

    public async Task CancelFileJobAsync(long id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"filejobs/{id}/cancel", null, ct), ct);

    public async Task AcknowledgeFileJobAsync(long id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"filejobs/{id}", ct), ct);

    public async Task DeleteFolderAsync(string share, string path, bool isFile = false, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"acl/folder?share={Uri.EscapeDataString(share)}&path={Uri.EscapeDataString(path)}&file={(isFile ? "true" : "false")}", ct), ct);

    public async Task<NetSnapshot> GetNetworkAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("network", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<NetSnapshot>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    /// <summary>Applique puis vérifie : ne revient qu'une fois le résultat connu (jusqu'à une trentaine de secondes).</summary>
    public async Task EditNetworkAsync(NetEditRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("network/edit", req, ct), ct);

    public async Task<OvsStatus> GetOvsAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("network/ovs", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<OvsStatus>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task SetOvsAsync(bool enabled, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("network/ovs", new OvsRequest(enabled), ct), ct);

    public async Task BondAsync(BondRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("network/bond", req, ct), ct);

    public async Task OvsUplinkAsync(OvsUplinkRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("network/ovs/uplink", req, ct), ct);

    public async Task PowerAsync(bool reboot, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync(reboot ? "system/reboot" : "system/shutdown", null, ct), ct);

    // ---- Clock and SSH
    public async Task<TimeStatus> GetTimeAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("system/time", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<TimeStatus>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task SetTimeAsync(SetTimeRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync("system/time", req, ct), ct);

    public async Task<SshStatus> GetSshAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("system/ssh", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<SshStatus>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task SetSshAsync(bool enabled, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync("system/ssh", new SetSshRequest(enabled), ct), ct);

    // ---- Mises à jour
    public async Task<UpdateStatus> GetUpdateStatusAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("system/update", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<UpdateStatus>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task SetUpdateSettingsAsync(SetUpdateSettingsRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync("system/update/settings", req, ct), ct);

    public async Task<AppUpdateInfo> CheckAppUpdateAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("system/update/check-app", null, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<AppUpdateInfo>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task<PackageUpdates> CheckPackageUpdatesAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("system/update/check-packages", null, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<PackageUpdates>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task InstallAppUpdateAsync(CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync("system/update/install-app", null, ct), ct);

    public async Task<AppInstallStatus> GetInstallStatusAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("system/update/install-status", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<AppInstallStatus>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task<PackageInstallProgress> GetPackageProgressAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("system/update/packages-progress", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<PackageInstallProgress>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task InstallPackagesAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("system/update/install-packages", new InstallPackagesRequest(names), ct), ct);

    public async Task<SystemStats> GetStatsAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("stats", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<SystemStats>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public Task<IReadOnlyList<SmartInfo>> GetSmartAsync(CancellationToken ct = default) => GetListAsync<SmartInfo>("smart", ct);

    // ---- Scheduled task scripts

    public Task<IReadOnlyList<ScriptRunStatus>> GetScriptRunsAsync(CancellationToken ct = default) => GetListAsync<ScriptRunStatus>("scripts/runs", ct);

    public async Task StartScriptAsync(ScriptRunRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("scripts/runs", req, ct), ct);

    public async Task CancelScriptAsync(string id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"scripts/runs/{Uri.EscapeDataString(id)}/cancel", null, ct), ct);

    public async Task AcknowledgeScriptAsync(string id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"scripts/runs/{Uri.EscapeDataString(id)}", ct), ct);

    // ---- SMART self-tests and TRIM
    public Task<IReadOnlyList<SelfTestStatus>> GetSelfTestsAsync(IEnumerable<string>? serials = null, CancellationToken ct = default)
    {
        var query = string.Join('&', (serials ?? []).Select(s => "serial=" + Uri.EscapeDataString(s)));
        return GetListAsync<SelfTestStatus>(query.Length == 0 ? "smart/selftests" : "smart/selftests?" + query, ct);
    }

    public async Task StartSelfTestAsync(SelfTestRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("smart/selftests", req, ct), ct);

    public Task<IReadOnlyList<PoolTrimStatus>> GetTrimStatusAsync(CancellationToken ct = default) => GetListAsync<PoolTrimStatus>("zfs/trim", ct);

    public async Task TrimPoolAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"zfs/pools/{Uri.EscapeDataString(name)}/trim", null, ct), ct);

    // ---- ZFS
    public Task<IReadOnlyList<PoolInfo>> GetPoolsAsync(CancellationToken ct = default) => GetListAsync<PoolInfo>("zfs/pools", ct);
    public Task<IReadOnlyList<DatasetInfo>> GetDatasetsAsync(CancellationToken ct = default) => GetListAsync<DatasetInfo>("zfs/datasets", ct);
    public Task<IReadOnlyList<SnapshotInfo>> GetSnapshotsAsync(CancellationToken ct = default) => GetListAsync<SnapshotInfo>("zfs/snapshots", ct);

    public async Task CreatePoolAsync(CreatePoolRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("zfs/pools", req, ct), ct);

    public async Task DestroyPoolAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"zfs/pools/{Uri.EscapeDataString(name)}", ct), ct);

    public async Task ScrubPoolAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"zfs/pools/{Uri.EscapeDataString(name)}/scrub", null, ct), ct);

    public async Task CreateDatasetAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("zfs/datasets", new CreateDatasetRequest(name), ct), ct);

    public async Task DestroyDatasetAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"zfs/datasets?name={Uri.EscapeDataString(name)}", ct), ct);

    public async Task CreateSnapshotAsync(string dataset, string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("zfs/snapshots", new CreateSnapshotRequest(dataset, name), ct), ct);

    public async Task DestroySnapshotAsync(string fullName, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"zfs/snapshots?name={Uri.EscapeDataString(fullName)}", ct), ct);

    // ---- Machines virtuelles
    // ---- LXC containers
    public async Task<LxcStatus> GetLxcStatusAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("lxc/status", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<LxcStatus>(ct) ?? new(LxcHostState.NotInstalled, null, [], false);
    }

    public Task<IReadOnlyList<LxcContainer>> GetLxcContainersAsync(CancellationToken ct = default) => GetListAsync<LxcContainer>("lxc/containers", ct);

    public Task<IReadOnlyList<LxcStats>> GetLxcStatsAsync(CancellationToken ct = default) => GetListAsync<LxcStats>("lxc/stats", ct);

    public Task<IReadOnlyList<LxcImage>> GetLxcImagesAsync(CancellationToken ct = default) => GetListAsync<LxcImage>("lxc/images", ct);

    public Task<IReadOnlyList<LxcCachedImage>> GetLxcCachedImagesAsync(CancellationToken ct = default) =>
        GetListAsync<LxcCachedImage>("lxc/cached-images", ct);

    public async Task DownloadLxcImageAsync(LxcImageRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("lxc/cached-images", req, ct), ct);

    public async Task DeleteLxcImageAsync(string distribution, string release, bool privileged, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"lxc/cached-images?distribution={Uri.EscapeDataString(distribution)}"
            + $"&release={Uri.EscapeDataString(release)}&privileged={(privileged ? "true" : "false")}", ct), ct);

    public async Task DeleteAllLxcImagesAsync(CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync("lxc/cached-images/all", ct), ct);

    public async Task<LxcDetail> GetLxcDetailAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"lxc/containers/{Uri.EscapeDataString(name)}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<LxcDetail>(ct) ?? throw new AgentException(Msg.F("The container “{0}” does not exist.", name));
    }

    public async Task SaveLxcSettingsAsync(string name, LxcSettings s, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"lxc/containers/{Uri.EscapeDataString(name)}/settings", s, ct), ct);

    public async Task<LxcIp> GetLxcIpAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"lxc/containers/{Uri.EscapeDataString(name)}/ip", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<LxcIp>(ct) ?? throw new AgentException(Msg.F("The container “{0}” does not exist.", name));
    }

    /// <summary>The network of a bridge ("" for the private network); null when the NAS has no address on it.</summary>
    public async Task<LxcIpNetwork?> GetLxcNetworkAsync(string bridge, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"lxc/network?bridge={Uri.EscapeDataString(bridge)}", ct);
        await EnsureOkAsync(r, ct);
        return r.StatusCode == System.Net.HttpStatusCode.NoContent ? null : await r.Content.ReadFromJsonAsync<LxcIpNetwork>(ct);
    }

    public async Task SaveLxcIpAsync(string name, SetLxcIpRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"lxc/containers/{Uri.EscapeDataString(name)}/ip", r, ct), ct);

    static string LxcFolderUrl(string name) => $"lxc/containers/{Uri.EscapeDataString(name)}/folders";

    public Task<IReadOnlyList<LxcFolder>> GetLxcFoldersAsync(string name, CancellationToken ct = default) => GetListAsync<LxcFolder>(LxcFolderUrl(name), ct);

    public async Task AddLxcFolderAsync(string name, AddLxcFolderRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(LxcFolderUrl(name), req, ct), ct);

    public async Task UpdateLxcFolderAsync(string name, string oldTarget, AddLxcFolderRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"{LxcFolderUrl(name)}?target={Uri.EscapeDataString(oldTarget)}", req, ct), ct);

    public async Task RemoveLxcFolderAsync(string name, string target, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"{LxcFolderUrl(name)}?target={Uri.EscapeDataString(target)}", ct), ct);

    static string LxcSnapshotUrl(string name) => $"lxc/containers/{Uri.EscapeDataString(name)}/snapshots";

    public Task<IReadOnlyList<LxcSnapshot>> GetLxcSnapshotsAsync(string name, CancellationToken ct = default) => GetListAsync<LxcSnapshot>(LxcSnapshotUrl(name), ct);

    public async Task CreateLxcSnapshotAsync(string name, string snapshot, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(LxcSnapshotUrl(name), new CreateLxcSnapshotRequest(snapshot), ct), ct);

    public async Task RestoreLxcSnapshotAsync(string name, string snapshot, IReadOnlyList<string> newer, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync($"{LxcSnapshotUrl(name)}/{Uri.EscapeDataString(snapshot)}/restore", new RestoreLxcSnapshotRequest(newer), ct), ct);

    public async Task DeleteLxcSnapshotAsync(string name, string snapshot, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"{LxcSnapshotUrl(name)}/{Uri.EscapeDataString(snapshot)}", ct), ct);

    public async Task ExportLxcAsync(string name, ExportLxcRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync($"lxc/containers/{Uri.EscapeDataString(name)}/export", req, ct), ct);

    public async Task<LxcArchive> GetLxcArchiveAsync(string place, string path, string file, CancellationToken ct = default)
    {
        using var r = await http.GetAsync(
            $"lxc/archive?place={Uri.EscapeDataString(place)}&path={Uri.EscapeDataString(path)}&file={Uri.EscapeDataString(file)}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<LxcArchive>(ct) ?? throw new AgentException(Msg.F("Choose an archive."));
    }

    public async Task RestoreLxcAsync(RestoreLxcRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("lxc/restore", req, ct), ct);

    public Task<IReadOnlyList<LxcJob>> GetLxcJobsAsync(CancellationToken ct = default) => GetListAsync<LxcJob>("lxc/jobs", ct);

    /// <summary>Null when the agent no longer knows it: its jobs live in its memory.</summary>
    public async Task<LxcJob?> GetLxcJobAsync(string id, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"lxc/jobs/{Uri.EscapeDataString(id)}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<LxcJob>(ct);
    }

    public async Task CancelLxcJobAsync(string id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"lxc/jobs/{Uri.EscapeDataString(id)}/cancel", null, ct), ct);

    public async Task DismissLxcJobAsync(string id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"lxc/jobs/{Uri.EscapeDataString(id)}", ct), ct);

    public async Task CreateLxcAsync(CreateLxcRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("lxc/containers", req, ct), ct);

    public async Task LxcActionAsync(string name, string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"lxc/containers/{Uri.EscapeDataString(name)}/{action}", null, ct), ct);

    public async Task<VmStatus> GetVmStatusAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("vm/status", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<VmStatus>(ct) ?? new(VmHostState.NotInstalled, null, false, []);
    }

    public Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default) => GetListAsync<VmInfo>("vm/machines", ct);

    public Task<IReadOnlyList<IsoFile>> GetIsosAsync(IEnumerable<string> shares, CancellationToken ct = default) =>
        GetListAsync<IsoFile>("vm/isos?shares=" + Uri.EscapeDataString(string.Join(',', shares)), ct);

    public async Task CreateVmAsync(CreateVmRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("vm/machines", req, ct), ct);

    public async Task VmActionAsync(string name, string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"vm/machines/{Uri.EscapeDataString(name)}/{action}", null, ct), ct);

    public async Task<VmConfig> GetVmConfigAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"vm/machines/{Uri.EscapeDataString(name)}/config", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<VmConfig>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    string VmUrl(string name, string tail) => $"vm/machines/{Uri.EscapeDataString(name)}/{tail}";

    public async Task SaveVmSettingsAsync(string name, VmSettings s, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync(VmUrl(name, "config"), s, ct), ct);

    public async Task AddVmDiskAsync(string name, AddVmDiskRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(VmUrl(name, "disks"), r, ct), ct);

    public async Task RemoveVmDiskAsync(string name, string target, bool deleteFile, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync(VmUrl(name, $"disks?target={Uri.EscapeDataString(target)}&deleteFile={deleteFile.ToString().ToLowerInvariant()}"), ct), ct);

    public async Task ResizeVmDiskAsync(string name, ResizeVmDiskRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(VmUrl(name, "disks/resize"), r, ct), ct);

    public async Task SetVmDiskFileAsync(string name, SetVmDiskFileRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(VmUrl(name, "disks/file"), r, ct), ct);

    public async Task SetVmCdromAsync(string name, SetVmCdromRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync(VmUrl(name, "cdrom"), r, ct), ct);

    public async Task AddVmNicAsync(string name, AddVmNicRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(VmUrl(name, "nics"), r, ct), ct);

    public async Task UpdateVmNicAsync(string name, UpdateVmNicRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync(VmUrl(name, "nics"), r, ct), ct);

    public async Task RemoveVmNicAsync(string name, string mac, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync(VmUrl(name, $"nics?mac={Uri.EscapeDataString(mac)}"), ct), ct);

    public Task<IReadOnlyList<VmSnapshot>> GetVmSnapshotsAsync(string name, CancellationToken ct = default) => GetListAsync<VmSnapshot>(VmUrl(name, "snapshots"), ct);

    public async Task CreateVmSnapshotAsync(string name, CreateVmSnapshotRequest r, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync(VmUrl(name, "snapshots"), r, ct), ct);

    public async Task VmSnapshotActionAsync(string name, string snapshot, string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync(VmUrl(name, $"snapshots/{Uri.EscapeDataString(snapshot)}/{action}"), null, ct), ct);

    public async Task<int> GetVmVncPortAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"vm/machines/{Uri.EscapeDataString(name)}/vnc", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<VmPort>(ct))?.Port ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    // ---- Docker
    public async Task<DockerStatus> GetDockerStatusAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("docker/status", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<DockerStatus>(ct) ?? new(DockerState.NotInstalled, null, null);
    }

    public Task<IReadOnlyList<ContainerInfo>> GetContainersAsync(CancellationToken ct = default) => GetListAsync<ContainerInfo>("docker/containers", ct);
    public Task<IReadOnlyList<ContainerStats>> GetContainerStatsAsync(CancellationToken ct = default) => GetListAsync<ContainerStats>("docker/stats", ct);
    public Task<IReadOnlyList<ImageInfo>> GetImagesAsync(CancellationToken ct = default) => GetListAsync<ImageInfo>("docker/images", ct);
    public Task<IReadOnlyList<DockerVolume>> GetDockerVolumesAsync(CancellationToken ct = default) => GetListAsync<DockerVolume>("docker/volumes", ct);
    public Task<IReadOnlyList<DockerNetwork>> GetDockerNetworksAsync(CancellationToken ct = default) => GetListAsync<DockerNetwork>("docker/networks", ct);
    public Task<IReadOnlyList<StackInfo>> GetStacksAsync(CancellationToken ct = default) => GetListAsync<StackInfo>("docker/stacks", ct);

    public async Task<string> GetContainerLogsAsync(string id, int tail, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"docker/containers/{Uri.EscapeDataString(id)}/logs?tail={tail}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadAsStringAsync(ct);
    }

    public async Task ContainerActionAsync(string id, string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"docker/containers/{Uri.EscapeDataString(id)}/{action}", null, ct), ct);

    public async Task RunContainerAsync(RunContainerRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("docker/containers", req, ct), ct);

    public async Task<ContainerSettings> GetContainerSettingsAsync(string id, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"docker/containers/{Uri.EscapeDataString(id)}/settings", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<ContainerSettings>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task UpdateContainerAsync(string id, RunContainerRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"docker/containers/{Uri.EscapeDataString(id)}", req, ct), ct);

    public async Task<ImageUpdateReport> GetImageUpdatesAsync(CancellationToken ct = default)
    {
        using var r = await http.GetAsync("docker/updates", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<ImageUpdateReport>(ct) ?? new(null, []);
    }

    public async Task<ImageUpdateReport> CheckImageUpdatesAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("docker/updates/check", null, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<ImageUpdateReport>(ct) ?? new(null, []);
    }

    public async Task<ContainerUpdateResult> UpdateContainerImageAsync(string id, CancellationToken ct = default)
    {
        using var r = await http.PostAsync($"docker/containers/{Uri.EscapeDataString(id)}/update-image", null, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<ContainerUpdateResult>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task<int> RemoveReplacedImagesAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("docker/images/remove-replaced", new ReplacedImagesRequest(ids), ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<RemovedImagesResult>(ct))?.Removed ?? 0;
    }

    public async Task PullImageAsync(string image, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("docker/images/pull", new PullImageRequest(image), ct), ct);

    public async Task<string> PruneImagesAsync(CancellationToken ct = default)
    {
        using var r = await http.PostAsync("docker/images/prune", null, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadAsStringAsync(ct);
    }

    public async Task RemoveImageAsync(string id, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"docker/images?id={Uri.EscapeDataString(id)}", ct), ct);

    public async Task CreateDockerVolumeAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("docker/volumes", new DockerNameRequest(name), ct), ct);

    public async Task RemoveDockerVolumeAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"docker/volumes?name={Uri.EscapeDataString(name)}", ct), ct);

    public async Task CreateDockerNetworkAsync(CreateNetworkRequest req, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("docker/networks", req, ct), ct);

    public async Task DockerServiceAsync(string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsJsonAsync("docker/service", new DockerServiceRequest(action), ct), ct);

    public async Task RemoveDockerNetworkAsync(string name, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.DeleteAsync($"docker/networks?name={Uri.EscapeDataString(name)}", ct), ct);

    public async Task<StackContent> GetStackAsync(string name, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"docker/stacks/{Uri.EscapeDataString(name)}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<StackContent>(ct) ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    public async Task<StackValidation> ValidateStackAsync(string? name, string content, string? env = null, CancellationToken ct = default)
    {
        using var r = await http.PostAsJsonAsync("docker/stacks/validate", new ValidateStackRequest(name, content, env), ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<StackValidation>(ct) ?? new(false, null, []);
    }

    public async Task SaveStackAsync(string name, string content, string? env = null, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PutAsJsonAsync($"docker/stacks/{Uri.EscapeDataString(name)}", new SaveStackRequest(content, env), ct), ct);

    public async Task StackActionAsync(string name, string action, CancellationToken ct = default) =>
        await EnsureOkAsync(await http.PostAsync($"docker/stacks/{Uri.EscapeDataString(name)}/{action}", null, ct), ct);

    /// <summary>Whether a real path exists on the NAS, and whether it is a folder.</summary>
    public async Task<PathInfo> GetPathInfoAsync(string path, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"files/info?path={Uri.EscapeDataString(path)}", ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<PathInfo>(ct) ?? new PathInfo(false, false);
    }

    public async Task<string> GetShareRootAsync(string share, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"shares/{Uri.EscapeDataString(share)}/path", ct);
        await EnsureOkAsync(r, ct);
        return (await r.Content.ReadFromJsonAsync<ShareRoot>(ct))?.Path ?? throw new AgentException(Msg.F("The agent answered {0}.", 204));
    }

    /// <summary>GET d'une liste ; une erreur de l'agent (ZFS absent, commande en échec) devient une AgentException lisible.</summary>
    async Task<IReadOnlyList<T>> GetListAsync<T>(string url, CancellationToken ct)
    {
        using var r = await http.GetAsync(url, ct);
        await EnsureOkAsync(r, ct);
        return await r.Content.ReadFromJsonAsync<List<T>>(ct) ?? [];
    }

    /// <summary>Transforme une réponse d'erreur de l'agent (ProblemDetails) en exception lisible.</summary>
    static async Task EnsureOkAsync(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        string? detail = null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("detail", out var d)) detail = d.GetString();
        }
        catch (JsonException) { }
        throw new AgentException(detail ?? Msg.F("The agent answered {0}.", (int)r.StatusCode));
    }
}
