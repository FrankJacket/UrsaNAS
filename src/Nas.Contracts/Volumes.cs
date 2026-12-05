namespace Nas.Contracts;

/// <summary>
/// A volume: a place where the NAS keeps data, whatever is under it. <c>Kind</c> is one of <see cref="VolumeKinds"/>.
/// <c>Devices</c> are the disks or partitions it is made of; <c>Group</c> is the ZFS pool a dataset belongs to.
/// </summary>
public sealed record VolumeInfo(string Name, string Kind, string MountPoint, string? FileSystem, long TotalBytes, long FreeBytes,
    IReadOnlyList<string> Devices, string? Group = null, string? Health = null);

/// <summary>
/// Creates a volume on free disks and mounts it for good as <c>/storage/Name</c>. <c>Kind</c>: <see cref="VolumeKinds.Disk"/> (one disk,
/// <c>Fs</c> ext4 or btrfs, <c>SizeMb</c> null for the whole disk) or <see cref="VolumeKinds.Btrfs"/> (two disks in a Btrfs mirror). Everything on the disks is erased.
/// </summary>
public sealed record CreateVolumeRequest(string Name, string Kind, string Fs, IReadOnlyList<string> Disks, long? SizeMb = null);

/// <summary>The volume mounted on <c>MountPoint</c> gets a new label: its name in the list.</summary>
public sealed record RenameVolumeRequest(string MountPoint, string Name);

public static partial class Rules
{
    public static string? ValidateCreateVolume(CreateVolumeRequest r)
    {
        if (ValidateRelabel(r.Name) is { } e0) return e0;
        if (ValidateMountName(r.Name) is { } e1) return e1;
        var count = r.Kind switch { VolumeKinds.Disk => 1, VolumeKinds.Btrfs => 2, _ => 0 };
        if (count == 0) return Msg.F("Unknown volume type.");
        if (r.Kind == VolumeKinds.Disk && r.Fs is not ("ext4" or "btrfs")) return Msg.F("Unknown file system.");
        if (r.Disks.Count != count || r.Disks.Distinct(StringComparer.Ordinal).Count() != count || r.Disks.Any(d => !IsDiskPath(d))) return Msg.F("Unknown disk.");
        if (r.SizeMb is { } mb && (r.Kind != VolumeKinds.Disk || mb < 64)) return Msg.F("The partition must be at least 64 MB.");
        return null;
    }
}

public static class VolumeKinds
{
    /// <summary>One disk or partition.</summary>
    public const string Disk = "Disk";
    /// <summary>A Btrfs file system spread over several disks (a mirror).</summary>
    public const string Btrfs = "Btrfs";
    /// <summary>A ZFS dataset (the root dataset of a pool included).</summary>
    public const string Zfs = "ZFS";
}

public static class VolumeBuilder
{
    /// <summary>The name of a volume without its ZFS pool.</summary>
    public static string ShortName(VolumeInfo v) => v.Kind == VolumeKinds.Zfs && v.Name.Contains('/') ? v.Name[(v.Name.IndexOf('/') + 1)..] : v.Name;

    /// <summary>Datasets the NAS keeps for its own use: not volumes of the user.</summary>
    static readonly string[] InternalDatasets = [LxcRules.StorageFolder, "ursanas-vm"];

    /// <summary>
    /// The volumes of the NAS, from what the other windows already know: the mounted drives (<paramref name="targets"/>, the root of
    /// each ZFS pool included), the disks (to find the members of a multi-disk Btrfs) and the ZFS pools and datasets.
    /// </summary>
    public static IReadOnlyList<VolumeInfo> Build(IEnumerable<DiskInfo> disks, IEnumerable<BackupTarget> targets, IEnumerable<PoolInfo> pools, IEnumerable<DatasetInfo> datasets)
    {
        var diskList = disks.ToList();
        var result = new List<VolumeInfo>();
        foreach (var t in targets.Where(t => !t.Remote && t.FileSystem != "zfs"))
        {
            var members = diskList.Where(d => d.MemberOf == t.Dir).Select(d => d.Path).Order(StringComparer.Ordinal).ToList();
            var kind = members.Count > 1 ? VolumeKinds.Btrfs : VolumeKinds.Disk;
            result.Add(new VolumeInfo(t.Name, kind, t.Dir, t.FileSystem, t.TotalBytes, t.FreeBytes,
                members.Count > 1 ? members : t.Device is { Length: > 0 } ? [t.Device] : []));
        }

        var poolList = pools.ToList();
        foreach (var d in datasets)
        {
            var parts = d.Name.Split('/');
            if (parts.Length < 2) continue; // the root of a pool is not a volume: data goes in a dataset of the pool
            if (parts.Skip(1).Any(p => InternalDatasets.Contains(p, StringComparer.Ordinal))) continue;
            if (!d.Mountpoint.StartsWith('/')) continue; // none, legacy: not reachable as a folder
            var pool = poolList.FirstOrDefault(p => p.Name == parts[0]);
            var devices = pool?.Devices.Where(x => x.Name.StartsWith("/dev/", StringComparison.Ordinal))
                .Select(x => x.Name).ToList() ?? [];
            result.Add(new VolumeInfo(d.Name, VolumeKinds.Zfs, d.Mountpoint, "zfs", d.UsedBytes + d.AvailBytes, d.AvailBytes, devices, parts[0], pool?.Health));
        }
        return result.OrderBy(v => v.Group ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
