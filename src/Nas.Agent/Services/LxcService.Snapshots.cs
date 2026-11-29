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
        return ReadConfig(name).Dataset is { } ds && IsOwnDataset(ds, name) ? await ReadSnapshotsAsync(ds, ct) ?? [] : [];
    }

    /// <summary>Also allowed while the container runs: the files are then as after a power cut.</summary>
    public Task CreateSnapshotAsync(string name, string snapshot) => WithDatasetAsync(name, snapshot, async ds =>
        await Ok("zfs", ["snapshot", ds + "@" + snapshot], "Creating the snapshot", CancellationToken.None));

    /// <summary>
    /// ZFS only goes back to the latest snapshot: the more recent ones are destroyed. <paramref name="newer"/> is what the
    /// user agreed to lose; nothing is done if the list is no longer the same.
    /// </summary>
    public Task RestoreSnapshotAsync(string name, string snapshot, IReadOnlyList<string> newer) => WithDatasetAsync(name, snapshot, async ds =>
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
    });

    public Task DeleteSnapshotAsync(string name, string snapshot) => WithDatasetAsync(name, snapshot, async ds =>
    {
        var ct = CancellationToken.None;
        var s = (await ReadSnapshotsAsync(ds, ct) ?? []).FirstOrDefault(s => s.Name == snapshot)
            ?? throw new OperationException(Msg.F("The snapshot “{0}” does not exist.", snapshot));
        EnsureFree(s);
        await Ok("zfs", ["destroy", ds + "@" + snapshot], "Deleting the snapshot", ct);
    });

    async Task WithDatasetAsync(string name, string snapshot, Func<string, Task> action)
    {
        if (Rules.ValidateSnapshotName(snapshot) is { } e) throw new OperationException(e);
        await _configGate.WaitAsync();
        try
        {
            EnsureNotBusy(name);
            await RequireAsync(name, CancellationToken.None);
            if (ReadConfig(name).Dataset is not { } ds || !IsOwnDataset(ds, name))
                throw new OperationException(Msg.F("Snapshots are only available for a container in its own ZFS dataset."));
            await action(ds);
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
