using System.Text.RegularExpressions;

namespace Nas.Contracts;

/// <summary>NotInstalled: the LXC commands are missing. Unsupported: containers are switched off on this processor architecture.</summary>
public enum LxcHostState { NotInstalled, Ready, Unsupported }

/// <param name="Bridges">Host bridges a container can be plugged into.</param>
/// <param name="Nat">The private LXC network (lxcbr0) exists.</param>
public sealed record LxcStatus(LxcHostState State, string? Version, IReadOnlyList<string> Bridges, bool Nat);

/// <param name="State">As LXC names it, in lower case: running, stopped, starting, stopping, frozen…</param>
/// <param name="Bridge">Empty for the private LXC network (NAT), otherwise the host bridge; null when the container has no network card.</param>
/// <param name="Addresses">IP addresses of a running container, without the link-local ones.</param>
/// <param name="RootFs">Folder holding the container's files.</param>
/// <param name="Dataset">ZFS dataset UrsaNAS created for this container, if any.</param>
public sealed record LxcContainer(string Name, string State, bool Privileged, string? Bridge, IReadOnlyList<string> Addresses, string RootFs, string? Dataset);

/// <summary>An image of the public catalog (images.linuxcontainers.org).</summary>
public sealed record LxcImage(string Distribution, string Release);

/// <summary>
/// <c>Bridge</c>: host bridge; empty = private LXC network (NAT). Storage: <c>StorageDir</c> (a mounted disk) or <c>Pool</c> (a ZFS pool,
/// with one dataset per container); both empty = system disk.
/// </summary>
public sealed record CreateLxcRequest(string Name, string Distribution, string Release, bool Privileged = false, string? Bridge = null,
    string? StorageDir = null, string? Pool = null);

/// <summary>The settings of a container that can be changed after its creation. Null means no limit.</summary>
/// <param name="Autostart">Started when the NAS starts.</param>
/// <param name="Bridge">Empty for the private LXC network (NAT), otherwise the host bridge; null when the container has no network card.</param>
/// <param name="SizeGb">Maximum size of the container's files: only for a container UrsaNAS put in its own ZFS dataset.</param>
public sealed record LxcSettings(bool Autostart, int? MemoryMb, int? Cpus, string? Bridge, int? SizeGb);

/// <param name="Managed">Created by UrsaNAS. The settings of other containers are shown but never changed.</param>
/// <param name="Mac">Address of the network card, kept when the network changes.</param>
public sealed record LxcDetail(LxcContainer Container, bool Managed, LxcSettings Settings, string? Mac, int HostCpus, int HostMemoryMb);

/// <summary>A snapshot of the files of a container kept in its own ZFS dataset.</summary>
/// <param name="UsedBytes">Space only this snapshot holds.</param>
/// <param name="Held">Protected by "zfs hold": it cannot be destroyed.</param>
/// <param name="Cloned">Clones were made from it: it cannot be destroyed while they exist.</param>
public sealed record LxcSnapshot(string Name, DateTimeOffset Created, long UsedBytes, bool Held, bool Cloned);

public sealed record CreateLxcSnapshotRequest(string Name);

/// <param name="Newer">The more recent snapshots the user agreed to lose.</param>
public sealed record RestoreLxcSnapshotRequest(IReadOnlyList<string> Newer);

public static class LxcRules
{
    public const int MinMemoryMb = 64, MaxMemoryMb = 4 * 1024 * 1024, MaxCpus = 512, MaxSizeGb = 1024 * 1024;

    /// <summary>The private network of the LXC package: NAT, with its own DHCP and DNS.</summary>
    public const string NatBridge = "lxcbr0";

    public static readonly IReadOnlyList<string> Actions = ["start", "shutdown", "stop", "remove"];

    /// <summary>File systems that can hold the files of a container (owners, permissions and links are needed).</summary>
    public static readonly IReadOnlyList<string> FileSystems = ["ext4", "xfs", "btrfs"];

    // A new container's name is also its host name.
    static readonly Regex NewName = new("^[A-Za-z0-9]([A-Za-z0-9-]{0,38}[A-Za-z0-9])?$", RegexOptions.CultureInvariant);
    // Containers made outside UrsaNAS may have other names; none can be mistaken for a command option or a path.
    static readonly Regex AnyName = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    static readonly Regex Distribution = new("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant);
    static readonly Regex Release = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$", RegexOptions.CultureInvariant);

    public static bool IsName(string? name) => name is not null && AnyName.IsMatch(name);
    public static bool IsImage(string? distribution, string? release) =>
        distribution is not null && release is not null && Distribution.IsMatch(distribution) && Release.IsMatch(release);

    public static string? ValidateName(string? name) => IsName(name) ? null : Msg.F("Invalid container name.");

    public static string? ValidateSettings(LxcSettings s)
    {
        if (s.MemoryMb is < MinMemoryMb or > MaxMemoryMb) return Msg.F("The memory limit must be {0} MB or more.", MinMemoryMb);
        if (s.Cpus is < 1 or > MaxCpus) return Msg.F("The processor limit must be 1 or more.");
        if (s.SizeGb is < 1 or > MaxSizeGb) return Msg.F("The maximum size must be 1 GB or more.");
        return Rules.ValidateBridge(s.Bridge);
    }

    public static string? ValidateCreate(CreateLxcRequest r)
    {
        if (string.IsNullOrEmpty(r.Name) || !NewName.IsMatch(r.Name))
            return Msg.F("Invalid container name: 1 to 40 characters (letters, digits and -), starting and ending with a letter or a digit.");
        if (!IsImage(r.Distribution, r.Release)) return Msg.F("Choose an image.");
        if (!string.IsNullOrEmpty(r.StorageDir) && !string.IsNullOrEmpty(r.Pool)) return Msg.F("Unknown setting.");
        // StorageDir is checked by the agent, which knows the configured roots and whether a disk is really mounted there.
        if (!string.IsNullOrEmpty(r.Pool) && Rules.ValidatePoolName(r.Pool) is { } e) return e;
        return Rules.ValidateBridge(r.Bridge);
    }
}
