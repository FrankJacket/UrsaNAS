using System.Globalization;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// Snapshots of the containers kept in their own ZFS dataset. They hold the container's files only: its configuration stays
/// in <c>Lxc:Path</c>. Clones are never destroyed (<c>zfs rollback -R</c> and <c>zfs destroy -R</c> are not used).
/// </summary>
public sealed partial class LxcService
{
    public async Task<IReadOnlyList<LxcSnapshot>> SnapshotsAsync(string name, CancellationToken ct = default)
    {
        await RequireAsync(name, ct);
        var c = ReadConfig(name);
        if (c.Dataset is { } ds && IsOwnDataset(ds, name)) return await ReadSnapshotsAsync(ds, ct) ?? [];
        return await FolderSnapshotsAsync(c.RootFs, ct);
    }

    // ---- Without ZFS: a snapshot is a copy of the container's files (rootfs), kept in a folder next to them. A file system that
    // can share blocks (Btrfs, XFS) makes the copy instant and almost free; elsewhere it is a full copy.

    const string SnapshotsFolder = "ursanas-snapshots";

    static string SnapshotsDir(string rootfs) => ParentOf(rootfs) + "/" + SnapshotsFolder;

    async Task<IReadOnlyList<LxcSnapshot>> FolderSnapshotsAsync(string rootfs, CancellationToken ct)
    {
        var dir = SnapshotsDir(rootfs);
        if (!Directory.Exists(dir)) return [];
        var list = new List<LxcSnapshot>();
        foreach (var d in new DirectoryInfo(dir).EnumerateDirectories().Where(d => d.LinkTarget is null && Rules.ValidateSnapshotName(d.Name) is null).OrderBy(d => d.CreationTimeUtc))
            list.Add(new LxcSnapshot(d.Name, new DateTimeOffset(d.CreationTimeUtc, TimeSpan.Zero), await SizeOfAsync(d.FullName, ct), false, false));
        return list;
    }

    async Task<long> SizeOfAsync(string folder, CancellationToken ct)
    {
        try
        {
            var r = await run.RunAsync("du", ["-sb", "--", folder], ct: ct);
            return r.ExitCode == 0 && long.TryParse(r.StdOut.Split('\t', ' ')[0], out var bytes) ? bytes : 0;
        }
        catch (System.ComponentModel.Win32Exception) { return 0; }
    }

    async Task CreateFolderSnapshotAsync(LxcConfig c, string snapshot, CancellationToken ct)
    {
        var dir = SnapshotsDir(c.RootFs);
        var dest = dir + "/" + snapshot;
        if (Directory.Exists(dest)) throw new OperationException(Msg.F("A snapshot named “{0}” already exists.", snapshot));
        Directory.CreateDirectory(dir);
        try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        try { await Ok("cp", ["-a", "--reflink=auto", "--", c.RootFs, dest], "Creating the snapshot", ct); }
        catch
        {
            await run.RunAsync("rm", ["-rf", "--", dest], ct: ct);
            throw;
        }
    }

    async Task RestoreFolderSnapshotAsync(string name, LxcConfig c, string snapshot, CancellationToken ct)
    {
        if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before restoring a snapshot."));
        var source = SnapshotsDir(c.RootFs) + "/" + snapshot;
        if (!Directory.Exists(source)) throw new OperationException(Msg.F("The snapshot “{0}” does not exist.", snapshot));
        // The current files are kept aside until the copy is done: a failure puts them back.
        var aside = c.RootFs + ".before-restore";
        if (Directory.Exists(aside)) throw new OperationException(Msg.F("The folder “{0}” already exists.", aside));
        await Ok("mv", ["--", c.RootFs, aside], "Restoring the snapshot", ct);
        try { await Ok("cp", ["-a", "--reflink=auto", "--", source, c.RootFs], "Restoring the snapshot", ct); }
        catch
        {
            await run.RunAsync("rm", ["-rf", "--", c.RootFs], ct: ct);
            await run.RunAsync("mv", ["--", aside, c.RootFs], ct: ct);
            throw;
        }
        await Ok("rm", ["-rf", "--", aside], "Restoring the snapshot", ct);
    }

    async Task DeleteFolderSnapshotAsync(LxcConfig c, string snapshot, CancellationToken ct)
    {
        var dest = SnapshotsDir(c.RootFs) + "/" + snapshot;
        if (!Directory.Exists(dest)) throw new OperationException(Msg.F("The snapshot “{0}” does not exist.", snapshot));
        await Ok("rm", ["-rf", "--", dest], "Deleting the snapshot", ct);
    }

    /// <summary>Also allowed while the container runs: the files are then as after a power cut.</summary>
    public Task CreateSnapshotAsync(string name, string snapshot) => WithStorageAsync(name, snapshot,
        async ds => await Ok("zfs", ["snapshot", ds + "@" + snapshot], "Creating the snapshot", CancellationToken.None),
        c => CreateFolderSnapshotAsync(c, snapshot, CancellationToken.None));

    /// <summary>
    /// ZFS only goes back to the latest snapshot: the more recent ones are destroyed. <paramref name="newer"/> is what the
    /// user agreed to lose; nothing is done if the list is no longer the same.
    /// </summary>
    public Task RestoreSnapshotAsync(string name, string snapshot, IReadOnlyList<string> newer) => WithStorageAsync(name, snapshot, async ds =>
    {
        var ct = CancellationToken.None;
        if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before restoring a snapshot."));
        var all = (await ReadSnapshotsAsync(ds, ct) ?? []).ToList();
        var index = all.FindIndex(s => s.Name == snapshot);
        if (index < 0) throw new OperationException(Msg.F("The snapshot “{0}” does not exist.", snapshot));
        var lost = all.Skip(index + 1).ToList();
        if (!lost.Select(s => s.Name).ToHashSet(StringComparer.Ordinal).SetEquals(newer))
            throw new OperationException(Msg.F("The snapshots have changed in the meantime: check the list and try again."));
        foreach (var s in lost) EnsureFree(s);
        // Without -r, ZFS itself refuses if a more recent snapshot appeared since the list was read.
        string[] args = lost.Count > 0 ? ["rollback", "-r", ds + "@" + snapshot] : ["rollback", ds + "@" + snapshot];
        await Ok("zfs", args, "Restoring the snapshot", ct);
    }, c => RestoreFolderSnapshotAsync(name, c, snapshot, CancellationToken.None));

    public Task DeleteSnapshotAsync(string name, string snapshot) => WithStorageAsync(name, snapshot, async ds =>
    {
        var ct = CancellationToken.None;
        var s = (await ReadSnapshotsAsync(ds, ct) ?? []).FirstOrDefault(s => s.Name == snapshot)
            ?? throw new OperationException(Msg.F("The snapshot “{0}” does not exist.", snapshot));
        EnsureFree(s);
        await Ok("zfs", ["destroy", ds + "@" + snapshot], "Deleting the snapshot", ct);
    }, c => DeleteFolderSnapshotAsync(c, snapshot, CancellationToken.None));

    /// <summary>A container in its own ZFS dataset snapshots the dataset; any other one copies its files (see <see cref="CreateFolderSnapshotAsync"/>).</summary>
    async Task WithStorageAsync(string name, string snapshot, Func<string, Task> onDataset, Func<LxcConfig, Task> onFolder)
    {
        if (Rules.ValidateSnapshotName(snapshot) is { } e) throw new OperationException(e);
        await _configGate.WaitAsync();
        try
        {
            EnsureNotBusy(name);
            await RequireAsync(name, CancellationToken.None);
            var c = ReadConfig(name);
            if (c.Dataset is { } ds && IsOwnDataset(ds, name)) await onDataset(ds);
            else
            {
                if (!Directory.Exists(c.RootFs)) throw new OperationException(Msg.F("Snapshots need the container's files in a folder of the NAS."));
                await onFolder(c);
            }
        }
        finally { _configGate.Release(); }
    }

    /// <summary>Oldest first; null when the dataset no longer exists.</summary>
    async Task<IReadOnlyList<LxcSnapshot>?> ReadSnapshotsAsync(string dataset, CancellationToken ct)
    {
        var text = await ListDatasetAsync(["list", "-H", "-p", "-t", "snapshot", "-d", "1", "-s", "createtxg", "-o", "name,used,creation,userrefs,clones", dataset], ct);
        return text is null ? null : LxcParser.Snapshots(text, dataset);
    }

    async Task<string?> ListDatasetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await run.RunAsync("zfs", args, ct: ct);
        if (r.ExitCode == 0) return r.StdOut;
        if (r.StdErr.Contains("dataset does not exist", StringComparison.Ordinal)) return null;
        throw new OperationException(Msg.F("{0} failed: {1}", "Reading the dataset", LastLines(r.StdErr)));
    }

    static void EnsureFree(LxcSnapshot s)
    {
        if (s.Held) throw new OperationException(Msg.F("The snapshot “{0}” is held (zfs hold): release it on the NAS first.", s.Name));
        if (s.Cloned) throw new OperationException(Msg.F("The snapshot “{0}” has clones: delete them on the NAS first.", s.Name));
    }

    /// <summary>
    /// Run before anything of the container is erased: refuses when its dataset could not be destroyed afterwards. Returns the
    /// snapshots that go with it, or null when the dataset no longer exists.
    /// </summary>
    async Task<IReadOnlyList<LxcSnapshot>?> CheckDatasetRemovalAsync(string dataset, CancellationToken ct)
    {
        var inside = await ListDatasetAsync(["list", "-H", "-r", "-d", "1", "-t", "filesystem,volume", "-o", "name", dataset], ct);
        if (inside is null) return null;
        if (inside.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(n => n != dataset))
            throw new OperationException(Msg.F("The dataset {0} contains other datasets: delete them on the NAS first.", dataset));
        var snapshots = await ReadSnapshotsAsync(dataset, ct);
        foreach (var s in snapshots ?? []) EnsureFree(s);
        return snapshots;
    }
}
