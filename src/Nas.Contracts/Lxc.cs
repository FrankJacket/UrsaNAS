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
/// <param name="Distribution">As the container's files tell it, "debian trixie" for example; null when unknown. Given by the list only.</param>
/// <param name="Autostart">Started when the NAS starts. Given by the list only.</param>
public sealed record LxcContainer(string Name, string State, bool Privileged, string? Bridge, IReadOnlyList<string> Addresses, string RootFs, string? Dataset,
    string? Distribution = null, bool Autostart = false, bool Managed = false);

/// <summary>What a running container uses.</summary>
/// <param name="CpuMicroseconds">Processor time used since it started: the percentage comes from two of these.</param>
/// <param name="SampleMilliseconds">When it was read, on a clock of the NAS that only moves forward.</param>
public sealed record LxcStats(string Name, long CpuMicroseconds, long SampleMilliseconds, long MemoryBytes);

/// <summary>An image of the public catalog (images.linuxcontainers.org).</summary>
/// <param name="Build">The date of its latest version, "20261117_13:00".</param>
public sealed record LxcImage(string Distribution, string Release, string? Build = null);

/// <summary>A copy of an image kept on the NAS: the next containers are created from it until it expires.</summary>
/// <param name="Privileged">In the cache of privileged containers; unprivileged containers have one of their own.</param>
/// <param name="Build">The date of its version, as in the catalog; null when unknown.</param>
/// <param name="Expires">After this, the next creation downloads the image again.</param>
public sealed record LxcCachedImage(string Distribution, string Release, bool Privileged, long SizeBytes, string? Build, DateTimeOffset? Expires)
{
    /// <summary>The catalog has a more recent version than this copy. Dates written this way sort as text.</summary>
    public bool IsOutdated(IEnumerable<LxcImage> catalog) =>
        Build is not null && catalog.Any(i => i.Distribution == Distribution && i.Release == Release && string.CompareOrdinal(i.Build, Build) > 0);
}

/// <summary>An image to download, or to bring up to date, in the cache of one kind of container.</summary>
public sealed record LxcImageRequest(string Distribution, string Release, bool Privileged);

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
/// <param name="RootFs">New folder of the container's files (a stopped container not in a ZFS dataset); null leaves it where it is. Nothing is copied: the files must already be there.</param>
public sealed record LxcSettings(bool Autostart, int? MemoryMb, int? Cpus, string? Bridge, int? SizeGb, string? RootFs = null);

/// <param name="Managed">Created by UrsaNAS. The settings of other containers are shown but never changed.</param>
/// <param name="Mac">Address of the network card, kept when the network changes.</param>
public sealed record LxcDetail(LxcContainer Container, bool Managed, LxcSettings Settings, string? Mac, int HostCpus, int HostMemoryMb);

/// <summary>How the first network card of a container gets its IPv4 address.</summary>
/// <param name="Supported">UrsaNAS knows the network files of this system. Otherwise the address is set inside the container.</param>
/// <param name="Manual">The address is fixed (written by UrsaNAS); otherwise it comes from DHCP.</param>
/// <param name="Domain">The domain a short name is completed with ("papageno" becomes "papageno.home.lan"); DHCP gives it, a fixed address needs it written.</param>
public sealed record LxcIp(bool Supported, bool Manual, string? Address, int? Prefix, string? Gateway, IReadOnlyList<string> Dns, string? Domain = null);

/// <summary>The IPv4 network a container card is connected to, as the NAS sees it: what a fixed address should fit in.</summary>
/// <param name="HostAddress">The address of the NAS on this network (the bridge's own address).</param>
/// <param name="Gateway">The router of this network, when the NAS uses it as its own default route; for the private network, the NAS itself.</param>
/// <param name="Domain">The search domain of the NAS, when this network is a bridge of the local network.</param>
public sealed record LxcIpNetwork(string HostAddress, int Prefix, string? Gateway, string? Domain = null);

/// <summary>The new way for a stopped container to get its address. Address, prefix, gateway and DNS servers only count when <c>Manual</c>.</summary>
public sealed record SetLxcIpRequest(bool Manual, string? Address, int? Prefix, string? Gateway, IReadOnlyList<string>? Dns, string? Domain = null);

/// <summary>A snapshot of the files of a container kept in its own ZFS dataset.</summary>
/// <param name="UsedBytes">Space only this snapshot holds.</param>
/// <param name="Held">Protected by "zfs hold": it cannot be destroyed.</param>
/// <param name="Cloned">Clones were made from it: it cannot be destroyed while they exist.</param>
public sealed record LxcSnapshot(string Name, DateTimeOffset Created, long UsedBytes, bool Held, bool Cloned);

public sealed record CreateLxcSnapshotRequest(string Name);

/// <param name="Newer">The more recent snapshots the user agreed to lose.</param>
public sealed record RestoreLxcSnapshotRequest(IReadOnlyList<string> Newer);

/// <summary>A folder of the NAS mounted in a container.</summary>
/// <param name="Path">The folder on the NAS.</param>
/// <param name="Target">Where it appears in the container.</param>
/// <param name="Problem">Why the container cannot be started with it, if so.</param>
public sealed record LxcFolder(string Path, string Target, bool ReadOnly, string? Problem);

/// <param name="Place">A share, or the path of a mounted drive.</param>
/// <param name="Path">The folder inside it; empty for the whole share or drive.</param>
/// <param name="Target">Where it appears in the container.</param>
public sealed record AddLxcFolderRequest(string Place, string Path, string Target, bool ReadOnly);

/// <summary>Where to write the archive of a container.</summary>
/// <param name="Place">A share, or the path of a mounted drive or remote storage.</param>
/// <param name="Path">The folder inside it; empty for the whole share or drive.</param>
/// <param name="JobId">For a scheduled export: the identifier its result is asked by, chosen by the caller (32 hexadecimal digits).</param>
/// <param name="Tag">For a scheduled export: the mark of the task, part of the name of the archive.</param>
/// <param name="Keep">For a scheduled export: how many archives of this container and this mark stay in the folder.</param>
public sealed record ExportLxcRequest(string Place, string Path, string? JobId = null, string? Tag = null, int Keep = 0);

/// <summary>
/// The container to make from an archive. <c>File</c> is in the folder given by <c>Place</c> and <c>Path</c>. Network and storage
/// are as in <see cref="CreateLxcRequest"/>.
/// </summary>
/// <param name="TrustPrivileged">The user accepted that the archive holds a privileged container.</param>
public sealed record RestoreLxcRequest(string Place, string Path, string File, string Name, string? Bridge = null, string? StorageDir = null,
    string? Pool = null, bool TrustPrivileged = false);

/// <summary>An archive found in a folder, as its own sheet describes it.</summary>
/// <param name="Bytes">Size of the archive.</param>
/// <param name="Bridge">Network of the exported container; null when it had no network card.</param>
/// <param name="SizeBytes">Space the files used when they were exported.</param>
/// <param name="Folders">NAS folders the exported container had: their content is not in the archive.</param>
/// <param name="Problem">Why it cannot be restored, if so.</param>
public sealed record LxcArchive(string File, long Bytes, string Name, DateTimeOffset Created, bool Privileged, string? Bridge, long SizeBytes,
    string? Distribution, IReadOnlyList<string> Folders, string? Problem);

/// <summary>The export or restore in progress, or the last one until it is dismissed. One runs at a time.</summary>
/// <param name="Name">The container.</param>
/// <param name="Percent">Null when it cannot be told.</param>
/// <param name="File">Full path of the archive.</param>
/// <param name="Warning">After an export, why the container that was running could not be started again; after a failed restore, what could not be removed.</param>
public sealed record LxcJob(string Id, LxcJobKind Kind, string Name, LxcJobState State, LxcJobStep Step, int? Percent, string File,
    string? Error, string? Warning, IReadOnlyList<string>? Deleted = null, string? RetentionError = null);

public enum LxcJobKind { Export, Restore }
public enum LxcJobState { Running, Done, Failed, Cancelled }
public enum LxcJobStep { Preparing, ShuttingDown, Archiving, Extracting, Checking, Restarting }

public static class LxcRules
{
    /// <summary>Folder UrsaNAS creates on a mounted disk, and dataset it creates in a ZFS pool, for the files of containers.</summary>
    public const string StorageFolder = "ursanas-lxc";

    /// <summary>Whether a dataset holds files of containers: it is theirs, and cannot be shared.</summary>
    public static bool IsStorageDataset(string dataset) => dataset.Split('/').Contains(StorageFolder);

    /// <summary>End of the name of every archive of a container.</summary>
    public const string ArchiveExtension = ".lxc.tar.zst";

    static string? ValidatePlace(string? place, string? path) =>
        string.IsNullOrEmpty(place) || path is null || path.Contains('\\') || path.Any(char.IsControl)
        || (path.Length > 0 && path.Split('/').Any(p => p is "" or "." or ".."))
            ? Msg.F("Choose a folder.") : null;

    /// <summary>How many archives a scheduled export keeps for each container: at most, and when nothing is said.</summary>
    public const int MaxKeptArchives = 1000, DefaultKeptArchives = 3;

    static readonly Regex JobIdPattern = new("^[0-9a-f]{32}\\z", RegexOptions.CultureInvariant);
    static readonly Regex TagPattern = new("^[a-z0-9]{1,16}\\z", RegexOptions.CultureInvariant);

    public static string? ValidateExport(ExportLxcRequest r) =>
        ValidatePlace(r.Place, r.Path)
        ?? (r is { JobId: null, Tag: null, Keep: 0 }
            || r.JobId is not null && JobIdPattern.IsMatch(r.JobId) && r.Tag is not null && TagPattern.IsMatch(r.Tag) && r.Keep is >= 1 and <= MaxKeptArchives
                ? null : Msg.F("Unknown setting."));

    public static bool IsArchiveFile(string? file) =>
        file is { Length: <= 255 } && file.EndsWith(ArchiveExtension, StringComparison.Ordinal) && file.Length > ArchiveExtension.Length
        && file[0] != '.' && !file.Contains('/') && !file.Contains('\\') && !file.Any(char.IsControl);

    public static string? ValidateRestore(RestoreLxcRequest r) =>
        ValidatePlace(r.Place, r.Path)
        ?? (IsArchiveFile(r.File) ? null : Msg.F("Choose an archive."))
        // The new container is checked as a new one; the image comes from the archive.
        ?? ValidateCreate(new CreateLxcRequest(r.Name, "archive", "archive", false, r.Bridge, r.StorageDir, r.Pool));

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

    /// <summary>A path in the container: complete, without "..", and not one of the folders the system provides.</summary>
    public static string? ValidateTarget(string? target) =>
        target is { Length: > 1 and <= 255 } && target[0] == '/' && !target.Contains('|') && !target.Contains('\\') && !target.Any(char.IsControl)
        && target[1..].Split('/').All(p => p is not ("" or "." or ".."))
        && target.Split('/')[1] is not ("proc" or "sys" or "dev")
            ? null : Msg.F("Invalid path in the container: a complete path such as /mnt/data is expected.");

    public static string? ValidateFolder(AddLxcFolderRequest r)
    {
        if (string.IsNullOrEmpty(r.Place) || r.Path is null || r.Path.Contains('\\') || r.Path.Any(char.IsControl)
            || (r.Path.Length > 0 && r.Path.Split('/').Any(p => p is "" or "." or "..")))
            return Msg.F("Choose a folder.");
        return ValidateTarget(r.Target);
    }

    /// <summary>
    /// Processor use between two readings, counted like Docker does: 100 is one whole processor. Null when the two cannot be
    /// compared, for example after the container was restarted.
    /// </summary>
    public static double? CpuPercent(LxcStats? before, LxcStats now) =>
        before is null || now.SampleMilliseconds <= before.SampleMilliseconds || now.CpuMicroseconds < before.CpuMicroseconds
            ? null : (now.CpuMicroseconds - before.CpuMicroseconds) / 10.0 / (now.SampleMilliseconds - before.SampleMilliseconds);

    public const int MaxDnsServers = 3;

    /// <summary>Four numbers from 0 to 255 written plainly ("192.168.1.50"): no short forms, no leading zeros.</summary>
    public static bool TryIpv4(string? text, out uint address)
    {
        address = 0;
        if (text is not { Length: >= 7 and <= 15 }) return false;
        var parts = text.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit) || part.Length > 1 && part[0] == '0' || int.Parse(part) > 255) return false;
            address = address << 8 | uint.Parse(part);
        }
        return true;
    }

    // An address a machine can have: not 0.x.x.x, not loopback, not multicast or reserved (224 and above).
    static bool IsUnicast(uint a) => a >> 24 is not (0 or 127) && a >> 24 < 224;

    static uint Mask(int prefix) => uint.MaxValue << (32 - prefix);

    /// <summary>Why a fixed IPv4 setting is refused; null when it is fine (always, for DHCP).</summary>
    public static string? ValidateIp(SetLxcIpRequest r)
    {
        if (!r.Manual) return null;
        if (!TryIpv4(r.Address, out var address) || !IsUnicast(address)) return Msg.F("Invalid IP address: four numbers from 0 to 255 are expected, such as 192.168.1.50.");
        if (r.Prefix is not (>= 1 and <= 30)) return Msg.F("Invalid prefix length: a number from 1 to 30 is expected (24 means 255.255.255.0).");
        var mask = Mask(r.Prefix.Value);
        if ((address & ~mask) == 0 || (address | mask) == uint.MaxValue) return Msg.F("This address is the address of the network or its broadcast address: choose another one.");
        if (!string.IsNullOrEmpty(r.Gateway))
        {
            if (!TryIpv4(r.Gateway, out var gateway) || !IsUnicast(gateway)) return Msg.F("Invalid gateway: four numbers from 0 to 255 are expected, such as 192.168.1.1.");
            if ((gateway & mask) != (address & mask) || gateway == address || (gateway & ~mask) == 0 || (gateway | mask) == uint.MaxValue)
                return Msg.F("The gateway must be another address of the same network.");
        }
        var dns = r.Dns ?? [];
        if (dns.Count > MaxDnsServers) return Msg.F("At most {0} DNS servers.", MaxDnsServers);
        foreach (var server in dns)
            if (!TryIpv4(server, out var a) || !IsUnicast(a)) return Msg.F("Invalid DNS server: four numbers from 0 to 255 are expected, such as 192.168.1.1.");
        if (dns.Distinct().Count() != dns.Count) return Msg.F("A DNS server is listed twice.");
        return string.IsNullOrEmpty(r.Domain) || IsDomain(r.Domain) ? null : Msg.F("Invalid search domain: names separated by dots are expected, such as home.lan.");
    }

    static readonly Regex DomainName = new(@"\A(?=.{1,253}\z)[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant);

    /// <summary>A domain name written plainly: letters, digits and hyphens, separated by dots. It is written in files, so nothing else passes.</summary>
    public static bool IsDomain(string? text) => text is not null && DomainName.IsMatch(text);

    /// <summary>
    /// Whether an address is on the network. Null when there is nothing to compare: the address is not complete yet or the network
    /// is not known. The prefix is the one the form shows, else the network's own.
    /// </summary>
    public static bool? InNetwork(string? address, int? prefix, LxcIpNetwork? network)
    {
        if (network is null || !TryIpv4(address?.Trim(), out var a) || !TryIpv4(network.HostAddress, out var host)) return null;
        var length = prefix is >= 1 and <= 30 ? prefix.Value : network.Prefix;
        if (length is < 1 or > 30) return null;
        var mask = Mask(length);
        return (a & mask) == (host & mask);
    }

    /// <summary>The network in the usual way, "192.168.84.0/24".</summary>
    public static string Subnet(LxcIpNetwork network)
    {
        if (!TryIpv4(network.HostAddress, out var host) || network.Prefix is < 1 or > 30) return network.HostAddress + "/" + network.Prefix;
        var start = host & Mask(network.Prefix);
        return $"{start >> 24}.{start >> 16 & 255}.{start >> 8 & 255}.{start & 255}/{network.Prefix}";
    }

    public static string? ValidateSettings(LxcSettings s)
    {
        if (s.MemoryMb is < MinMemoryMb or > MaxMemoryMb) return Msg.F("The memory limit must be {0} MB or more.", MinMemoryMb);
        if (s.Cpus is < 1 or > MaxCpus) return Msg.F("The processor limit must be 1 or more.");
        if (s.SizeGb is < 1 or > MaxSizeGb) return Msg.F("The maximum size must be 1 GB or more.");
        if (s.RootFs is not null && (!s.RootFs.StartsWith('/') || s.RootFs.EndsWith('/') || s.RootFs.Length > 255 || s.RootFs.Any(char.IsControl) || s.RootFs.Split('/').Any(p => p is "." or "..")))
            return Msg.F("The storage location must be the folder of the container's files on a mounted drive.");
        return Rules.ValidateBridge(s.Bridge);
    }

    public static string? ValidateCreate(CreateLxcRequest r)
    {
        if (string.IsNullOrEmpty(r.Name) || !NewName.IsMatch(r.Name))
            return Msg.F("Invalid container name: 1 to 40 characters (letters, digits and -), starting and ending with a letter or a digit.");
        if (!IsImage(r.Distribution, r.Release)) return Msg.F("Choose an image.");
        if (!string.IsNullOrEmpty(r.StorageDir) && !string.IsNullOrEmpty(r.Pool)) return Msg.F("Unknown setting.");
        // StorageDir is checked by the agent, which knows the configured roots and whether a disk is really mounted there.
        // The pool, or a dataset of a pool (a ZFS volume): the container gets its own dataset inside it.
        if (!string.IsNullOrEmpty(r.Pool) && (r.Pool.Contains('/') ? Rules.ValidateDatasetName(r.Pool) : Rules.ValidatePoolName(r.Pool)) is { } e) return e;
        return Rules.ValidateBridge(r.Bridge);
    }
}
