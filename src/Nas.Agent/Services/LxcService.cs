using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>What UrsaNAS reads in the configuration file of a container.</summary>
/// <param name="Managed">The container was created by UrsaNAS.</param>
/// <param name="StartAuto">LXC's own start at boot (<c>lxc.start.auto</c>), which UrsaNAS does not use.</param>
public sealed record LxcConfig(bool Privileged, string? Link, string RootFs, string? Dataset,
    bool Managed = false, string? Mac = null, int? MemoryMb = null, int? Cpus = null, bool StartAuto = false);

public static class LxcParser
{
    /// <summary>The comment that records the ZFS dataset UrsaNAS created for a container. LXC ignores it.</summary>
    public const string DatasetMarker = "# ursanas.dataset =";

    /// <summary>The comment that marks a container as created by UrsaNAS: only those have settings.</summary>
    public const string ManagedMarker = "# ursanas.managed = true";

    public const string MemoryKey = "lxc.cgroup2.memory.max", SwapKey = "lxc.cgroup2.memory.swap.max", CpuKey = "lxc.cgroup2.cpu.max",
        LinkKey = "lxc.net.0.link", StartAutoKey = "lxc.start.auto", MountKey = "lxc.mount.entry";

    /// <summary>The comment that records a NAS folder UrsaNAS mounts in a container: ro or rw|target|mount point|place|folder.</summary>
    public const string FolderMarker = "# ursanas.folder =";

    public static IReadOnlyList<LxcMount> Mounts(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Where(l => l.StartsWith(FolderMarker, StringComparison.Ordinal))
            .Select(l => l[FolderMarker.Length..].Trim().Split('|'))
            .Where(p => p.Length == 5 && p[0] is "ro" or "rw" && LxcRules.ValidateTarget(p[1]) is null)
            .Select(p => new LxcMount(p[1], p[0] == "ro", p[2], p[3], p[4]))
            .ToList();

    /// <summary>Where each lxc.mount.entry line mounts, in the container.</summary>
    public static IEnumerable<(string Line, string Target)> MountEntries(IEnumerable<string> lines)
    {
        foreach (var line in lines)
            if (Split(line.Trim()) is (MountKey, var value) && value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } f)
                yield return (line, f[1]);
    }

    // The format of /etc/fstab: spaces are written in octal.
    static string Field(string text) => text.Replace("\\", "\\134").Replace(" ", "\\040").Replace("\t", "\\011");

    /// <summary>The target as LXC wants it: relative to the root of the container.</summary>
    public static string EntryTarget(string target) => Field(target.TrimStart('/'));

    /// <summary>The line LXC reads.</summary>
    public static string MountLine(LxcMount m, bool privileged)
    {
        var options = "bind" + (m.ReadOnly ? ",ro" : "") + (privileged ? "" : ",idmap=container") + ",nosuid,nodev,create=dir";
        return $"{MountKey} = {Field(m.Path)} {EntryTarget(m.Target)} none {options} 0 0";
    }

    public static List<string> AddMount(IEnumerable<string> lines, LxcMount m, bool privileged) =>
        [.. lines, $"{FolderMarker} {(m.ReadOnly ? "ro" : "rw")}|{m.Target}|{m.MountPoint}|{m.Place}|{m.Path}", MountLine(m, privileged)];

    public static List<string> RemoveMount(IReadOnlyList<string> lines, string target)
    {
        var entries = MountEntries(lines).Where(e => e.Target == EntryTarget(target)).Select(e => e.Line).ToHashSet(StringComparer.Ordinal);
        return lines.Where(l => !entries.Contains(l)
            && !(l.Trim().StartsWith(FolderMarker, StringComparison.Ordinal) && l.Split('|') is { Length: 5 } p && p[1] == target)).ToList();
    }

    /// <summary>The distribution an os-release file describes: its identifier, then its code name or else its version.</summary>
    public static string? Distribution(string? osRelease)
    {
        if (osRelease is null) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in osRelease.Split('\n'))
            if (Split(line.Trim()) is var (key, value))
            {
                // Written by the container: only short, plain words are shown.
                var text = value.Trim('"', '\'');
                if (text.Length is > 0 and <= 40 && text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or ' '))
                    values[key] = text;
            }
        if (!values.TryGetValue("ID", out var id)) return null;
        var release = values.GetValueOrDefault("VERSION_CODENAME") ?? values.GetValueOrDefault("VERSION_ID");
        return release is null ? id : id + " " + release;
    }

    /// <summary>A value of a control group file made of "name number" lines.</summary>
    public static long? Stat(string? text, string name)
    {
        foreach (var line in (text ?? "").Split('\n'))
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var key, var number] && key == name
                && long.TryParse(number.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return value;
        return null;
    }

    /// <summary>
    /// The hooks that check the NAS folders at every start: ours are replaced, and removed when <paramref name="command"/> is
    /// null. Hooks written by someone else are left alone.
    /// </summary>
    public static List<string> SetCheckHooks(IEnumerable<string> lines, string? command)
    {
        var kept = lines.Where(l => !(Split(l.Trim()) is ("lxc.hook.pre-start" or "lxc.hook.start-host", var value)
            && value.Contains(" " + LxcCheckCommand.Verb + " ", StringComparison.Ordinal))).ToList();
        if (command is not null)
            foreach (var phase in new[] { LxcService.BeforeMounts, LxcService.AfterMounts })
                kept.Add($"lxc.hook.{phase} = {command} {phase}");
        return kept;
    }

    public static LxcConfig Config(IEnumerable<string> lines)
    {
        bool mapped = false, managed = false, startAuto = false;
        string? link = null, dataset = null, mac = null;
        int? memory = null, cpus = null;
        var rootfs = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith(DatasetMarker, StringComparison.Ordinal)) { dataset = line[DatasetMarker.Length..].Trim(); continue; }
            if (line == ManagedMarker) { managed = true; continue; }
            if (Split(line) is not var (key, value)) continue;
            if (key == "lxc.idmap") mapped = true;
            else if (key == LinkKey) link = value;
            else if (key == "lxc.net.0.hwaddr") mac = value;
            else if (key == MemoryKey) memory = MemoryMb(value);
            else if (key == CpuKey) cpus = Cpus(value);
            else if (key == StartAutoKey) startAuto = value == "1";
            else if (key == "lxc.rootfs.path") rootfs = value[(value.IndexOf(':') + 1)..]; // "dir:/path" or "/path"
        }
        // Containers made by the first version have no marker of their own; the dataset marker proves the same thing.
        return new LxcConfig(!mapped, link, rootfs, dataset, managed || dataset is not null, mac, memory, cpus, startAuto);
    }

    static (string Key, string Value)? Split(string line)
    {
        var eq = line.IndexOf('=');
        return eq <= 0 || line[0] == '#' ? null : (line[..eq].Trim(), line[(eq + 1)..].Trim());
    }

    /// <summary>A cgroup memory limit ("max", bytes, or a number followed by K, M or G), in MB, rounded up; null without a limit.</summary>
    public static int? MemoryMb(string value)
    {
        if (value.Length == 0) return null;
        long unit = char.ToUpperInvariant(value[^1]) switch { 'K' => 1L << 10, 'M' => 1L << 20, 'G' => 1L << 30, _ => 1 };
        var digits = unit == 1 ? value : value[..^1];
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > long.MaxValue / unit - 1) return null;
        return (int)Math.Min(int.MaxValue, (n * unit + (1 << 20) - 1) >> 20);
    }

    /// <summary>A cgroup processor limit ("quota period"), as a number of processors, rounded up; null without a limit.</summary>
    public static int? Cpus(string value)
    {
        var f = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length == 0 || !long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)) return null;
        long period = 100_000;
        if (f.Length > 1 && !long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out period)) return null;
        return period <= 0 ? null : (int)Math.Clamp((quota + period - 1) / period, 1, int.MaxValue);
    }

    /// <summary>
    /// The configuration with one key set to a value, or removed (null). The first line of the key keeps its place, its other
    /// lines go (the last one would win), and every other line is kept as it is.
    /// </summary>
    public static List<string> Set(IEnumerable<string> lines, string key, string? value)
    {
        var result = new List<string>();
        var done = false;
        foreach (var line in lines)
        {
            if (Split(line.Trim()) is not var (k, _) || k != key) { result.Add(line); continue; }
            if (!done && value is not null) result.Add(key + " = " + value);
            done = true;
        }
        if (!done && value is not null) result.Add(key + " = " + value);
        return result;
    }

    /// <summary>Output of <c>lxc-info -iH</c>: one address per line. Link-local addresses are left out.</summary>
    /// <summary>"zfs list -H -p -o name,used,creation,userrefs,clones" for the snapshots of one dataset.</summary>
    public static IReadOnlyList<LxcSnapshot> Snapshots(string text, string dataset) =>
        text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t'))
            .Where(c => c.Length >= 5 && c[0].StartsWith(dataset + "@", StringComparison.Ordinal))
            .Select(c => new LxcSnapshot(c[0][(dataset.Length + 1)..], DateTimeOffset.FromUnixTimeSeconds(Number(c[2])), Number(c[1]),
                Number(c[3]) > 0, c[4].Trim() is not ("" or "-")))
            .ToList();

    static long Number(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public static IReadOnlyList<string> Addresses(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => !a.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("169.254.", StringComparison.Ordinal))
            .ToList();
}

/// <summary>
/// LXC system containers, run with the lxc-* commands (no shell, apart from setting the umask). A container is started through the
/// lxc@ systemd unit of the LXC package, so that it keeps running when the agent restarts (an update, for example).
/// The configuration of every container is in <c>Lxc:Path</c>; its files can be elsewhere (mounted disk or ZFS dataset).
/// </summary>
public sealed partial class LxcService(ICommandRunner run, VmService vm, BackupService backup, ILxcImageSource images, IConfiguration cfg, AclService acl,
    ILxcArchiver archiver)
{
    /// <summary>First host user ID given to the root of unprivileged containers. They all share this range.</summary>
    public const int IdBase = 1_000_000;
    public const int IdCount = 65_536;
    /// <summary>Folder UrsaNAS creates on a mounted disk, and dataset it creates in a ZFS pool.</summary>
    public const string Folder = LxcRules.StorageFolder;

    readonly SemaphoreSlim _gate = new(1, 1); // creations and deletions; starting and stopping do not wait for a download
    readonly SemaphoreSlim _configGate = new(1, 1); // changes of an existing container; they do not wait for a download

    bool Fake => cfg["URSANAS_FAKE"] == "1";
    public static string FakeRoot => Path.Combine(Path.GetTempPath(), "ursanas-fake-lxc").Replace((char)92, (char)47);
    public string LxcPath => cfg["Lxc:Path"] ?? (Fake ? FakeRoot : "/var/lib/lxc");
    string DefaultConf => cfg["Lxc:DefaultConf"] ?? "/etc/lxc/default.conf";
    string SubUid => cfg["Lxc:SubUid"] ?? (Fake ? Path.Combine(FakeRoot, ".subuid") : "/etc/subuid");
    string SubGid => cfg["Lxc:SubGid"] ?? (Fake ? Path.Combine(FakeRoot, ".subgid") : "/etc/subgid");
    string NetDir => cfg["Vm:NetDir"] ?? "/sys/class/net";
    string UnprivilegedCache => cfg["Lxc:CacheDir"] ?? (Fake ? FakeRoot + "/.cache" : "/var/cache/ursanas-lxc");
    string UnitDir => cfg["Lxc:UnitDir"] ?? (Fake ? FakeRoot + "/.units" : "/etc/systemd/system");

    // ---- State

    public async Task<LxcStatus> StatusAsync(CancellationToken ct = default)
    {
        // Containers use x86-64 images only for now: they are switched off elsewhere.
        if (!HostPlatform.IsOfficial(cfg)) return new(LxcHostState.Unsupported, null, [], false);
        CommandResult v;
        try { v = await run.RunAsync("lxc-ls", ["--version"], ct: ct); }
        catch (Win32Exception) { return new(LxcHostState.NotInstalled, null, [], false); }
        if (v.ExitCode != 0) return new(LxcHostState.NotInstalled, null, [], false);
        return new(LxcHostState.Ready, v.StdOut.Trim(), await vm.BridgesAsync(ct), Fake || Directory.Exists(Path.Combine(NetDir, LxcRules.NatBridge)));
    }

    public Task<IReadOnlyList<LxcImage>> ImagesAsync(CancellationToken ct = default) => images.ListAsync(ct);

    public async Task<IReadOnlyList<LxcContainer>> ListAsync(CancellationToken ct = default)
    {
        var list = new List<LxcContainer>();
        foreach (var name in await NamesAsync(ct))
        {
            var state = await StateAsync(name, ct);
            IReadOnlyList<string> addresses = [];
            if (state == "running")
            {
                var r = await run.RunAsync("lxc-info", ["-n", name, "-iH"], ct: ct);
                if (r.ExitCode == 0) addresses = LxcParser.Addresses(r.StdOut);
            }
            var c = ReadConfig(name);
            list.Add(new LxcContainer(name, state, c.Privileged, Bridge(c), addresses, c.RootFs, c.Dataset,
                Distribution(c.RootFs), await AutostartAsync(name, c, ct), c.Managed));
        }
        return list;
    }

    static string? Bridge(LxcConfig c) => c.Link is null ? null : c.Link == LxcRules.NatBridge ? "" : c.Link;

    public async Task<LxcDetail> DetailAsync(string name, CancellationToken ct = default)
    {
        await RequireAsync(name, ct);
        var state = await StateAsync(name, ct);
        IReadOnlyList<string> addresses = [];
        if (state == "running")
        {
            var r = await run.RunAsync("lxc-info", ["-n", name, "-iH"], ct: ct);
            if (r.ExitCode == 0) addresses = LxcParser.Addresses(r.StdOut);
        }
        var c = ReadConfig(name);
        var settings = new LxcSettings(await AutostartAsync(name, c, ct), c.MemoryMb, c.Cpus, Bridge(c), await SizeGbAsync(name, c, ct));
        var memory = (int)Math.Min(int.MaxValue, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20);
        return new LxcDetail(new LxcContainer(name, state, c.Privileged, Bridge(c), addresses, c.RootFs, c.Dataset),
            c.Managed, settings, c.Mac, Environment.ProcessorCount, memory);
    }

    async Task RequireAsync(string name, CancellationToken ct)
    {
        if (LxcRules.ValidateName(name) is { } e) throw new OperationException(e);
        if (!(await NamesAsync(ct)).Contains(name)) throw new OperationException(Msg.F("The container “{0}” does not exist.", name));
    }

    static string Unit(string name) => "lxc@" + name + ".service";

    // Either our way (the systemd unit is enabled) or LXC's own, set by hand in the configuration.
    async Task<bool> AutostartAsync(string name, LxcConfig c, CancellationToken ct) =>
        c.StartAuto || await UnitEnabledAsync(name, ct);

    async Task<bool> UnitEnabledAsync(string name, CancellationToken ct) =>
        (await run.RunAsync("systemctl", ["is-enabled", Unit(name)], ct: ct)).StdOut.Trim() == "enabled";

    async Task<int?> SizeGbAsync(string name, LxcConfig c, CancellationToken ct)
    {
        if (c.Dataset is not { } ds || !IsOwnDataset(ds, name)) return null;
        var text = (await Ok("zfs", ["get", "-H", "-p", "-o", "value", "refquota", ds], "Reading the dataset", ct)).Trim();
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes > 0
            ? (int)Math.Min(int.MaxValue, (bytes + (1L << 30) - 1) >> 30) : null;
    }

    // ---- Settings

    /// <summary>
    /// Start at boot and the maximum size apply at once; memory, processors and network only to a stopped container. What is
    /// not changed is left exactly as it is written.
    /// </summary>
    public async Task SaveSettingsAsync(string name, LxcSettings s)
    {
        if (LxcRules.ValidateSettings(s) is { } e) throw new OperationException(e);
        await _configGate.WaitAsync();
        try { await SaveSettingsCoreAsync(name, s); }
        finally { _configGate.Release(); }
    }

    async Task SaveSettingsCoreAsync(string name, LxcSettings s)
    {
        var ct = CancellationToken.None; // saving is not abandoned halfway
        EnsureNotBusy(name);
        await RequireAsync(name, ct);
        var c = ReadConfig(name);
        if (!c.Managed) throw new OperationException(Msg.F("UrsaNAS did not create the container “{0}”: its settings are not changed here.", name));

        var moved = s.RootFs is not null && s.RootFs != c.RootFs;
        if (moved)
        {
            if (c.Dataset is not null) throw new OperationException(Msg.F("The storage location of a container in a ZFS dataset cannot be changed here."));
            if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before changing its storage location."));
            // A sanity check, not a copy: the container's files must already be in the new folder.
            if (!backup.IsInPlaces(s.RootFs!)) throw new OperationException(Msg.F("The storage location must be the folder of the container's files in a share or on a mounted drive."));
            if (new DirectoryInfo(s.RootFs!).LinkTarget is not null || !Directory.Exists(s.RootFs + "/etc"))
                throw new OperationException(Msg.F("The folder “{0}” does not hold a container's files.", s.RootFs));
        }
        var memory = s.MemoryMb != c.MemoryMb;
        var cpus = s.Cpus != c.Cpus;
        var network = s.Bridge is not null && c.Link is not null && s.Bridge != Bridge(c);
        if ((memory || cpus || network) && await StateAsync(name, ct) != "stopped")
            throw new OperationException(Msg.F("Stop the container before changing its memory, processors or network."));
        var link = c.Link;
        if (network)
        {
            var status = await StatusAsync(ct);
            if (s.Bridge!.Length == 0)
            {
                if (!status.Nat) throw new OperationException(Msg.F("The private LXC network (lxcbr0) is not running on the NAS."));
                link = LxcRules.NatBridge;
            }
            else
            {
                if (!status.Bridges.Contains(s.Bridge)) throw new OperationException(Msg.F("The network bridge “{0}” does not exist.", s.Bridge));
                link = s.Bridge;
            }
        }

        // The size first: ZFS may refuse it (smaller than what is used), and then nothing else has changed.
        if (s.SizeGb != await SizeGbAsync(name, c, ct))
        {
            if (c.Dataset is not { } ds || !IsOwnDataset(ds, name))
                throw new OperationException(Msg.F("A maximum size can only be set for a container in its own ZFS dataset."));
            var quota = s.SizeGb is { } gb ? gb.ToString(CultureInfo.InvariantCulture) + "G" : "none";
            await Ok("zfs", ["set", "refquota=" + quota, ds], "Setting the maximum size", ct);
        }

        var lines = (await File.ReadAllLinesAsync(ConfigFile(name), ct)).ToList();
        var changed = false;
        if (memory)
        {
            lines = LxcParser.Set(lines, LxcParser.MemoryKey, s.MemoryMb is { } mb ? mb.ToString(CultureInfo.InvariantCulture) + "M" : null);
            // Without this, a container over its limit would go on in swap.
            lines = LxcParser.Set(lines, LxcParser.SwapKey, s.MemoryMb is null ? null : "0");
            changed = true;
        }
        if (cpus)
        {
            lines = LxcParser.Set(lines, LxcParser.CpuKey, s.Cpus is { } n ? (n * 100_000).ToString(CultureInfo.InvariantCulture) + " 100000" : null);
            changed = true;
        }
        if (network) { lines = LxcParser.Set(lines, LxcParser.LinkKey, link); changed = true; }
        var rootfs = moved ? s.RootFs! : c.RootFs;
        if (moved)
        {
            DrivePassage.Open(rootfs + "/x", DrivePassage.RootsFor(cfg)); // the container's account must be able to walk down to it
            lines = LxcParser.Set(lines, "lxc.rootfs.path", "dir:" + rootfs);
            changed = true;
        }

        var enabled = await UnitEnabledAsync(name, ct);
        // LXC's own start at boot would start the container a second way: our unit replaces it, or nothing does.
        if (c.StartAuto && (!s.Autostart || !enabled)) { lines = LxcParser.Set(lines, LxcParser.StartAutoKey, null); changed = true; }
        if (changed) WriteConfig(name, lines);

        if (s.Autostart) await EnableAutostartAsync(name, rootfs, MountPaths(name), enabled, ct);
        else
        {
            if (enabled) await Ok("systemctl", ["disable", Unit(name)], "Setting up the start at boot", ct);
            await RemoveDropInAsync(name, ct);
        }
    }

    /// <summary>Replaces the configuration at once, keeping the previous one next to it and the file's own permissions.</summary>
    void WriteConfig(string name, IReadOnlyList<string> lines)
    {
        var config = ConfigFile(name);
        var temp = config + ".ursanas-new";
        File.Copy(config, config + ".ursanas-bak", true);
        File.Copy(config, temp, true);
        File.WriteAllText(temp, string.Join('\n', lines) + "\n");
        File.Move(temp, config, true);
    }

    string DropInDir(string name) => UnitDir + "/" + Unit(name) + ".d";
    string DropInFile(string name) => DropInDir(name) + "/ursanas.conf";

    /// <summary>
    /// What the lxc@ unit of this container waits for at boot: the host bridges (the LXC unit only waits for lxcbr0) and the
    /// disks that hold its files and its NAS folders (a disk mounted with "nofail" is not waited for otherwise).
    /// </summary>
    public static string DropIn(string rootfs, params IEnumerable<string> folders)
    {
        static string Requires(string path) => path.StartsWith('/') && !path.Any(char.IsControl)
            ? $"RequiresMountsFor=\"{path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%")}\"\n" : "";
        return "# Written by UrsaNAS: at boot, the container waits for its network and its storage.\n"
            + "[Unit]\n"
            + "Wants=network-online.target\n"
            + "After=network-online.target openvswitch-switch.service networking.service zfs-mount.service\n"
            + Requires(rootfs) + string.Concat(folders.Select(Requires));
    }

    async Task EnableAutostartAsync(string name, string rootfs, IReadOnlyList<string> folders, bool enabled, CancellationToken ct)
    {
        var content = DropIn(rootfs, folders);
        var file = DropInFile(name);
        if (!File.Exists(file) || await File.ReadAllTextAsync(file, ct) != content)
        {
            Directory.CreateDirectory(DropInDir(name));
            await File.WriteAllTextAsync(file, content, ct);
            // The agent's umask hides new files from other accounts; unit files are meant to be readable.
            await Ok("chmod", ["0755", DropInDir(name)], "Setting up the start at boot", ct);
            await Ok("chmod", ["0644", file], "Setting up the start at boot", ct);
            await Ok("systemctl", ["daemon-reload"], "Setting up the start at boot", ct);
        }
        if (!enabled) await Ok("systemctl", ["enable", Unit(name)], "Setting up the start at boot", ct);
    }

    async Task RemoveDropInAsync(string name, CancellationToken ct)
    {
        if (!File.Exists(DropInFile(name))) return;
        File.Delete(DropInFile(name));
        try { Directory.Delete(DropInDir(name)); } catch (IOException) { } // other files may have been added by hand
        await Ok("systemctl", ["daemon-reload"], "Setting up the start at boot", ct);
    }

    async Task<IReadOnlyList<string>> NamesAsync(CancellationToken ct) =>
        (await Ok("lxc-ls", ["-1"], "Listing containers", ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(LxcRules.IsName).ToList();

    async Task<string> StateAsync(string name, CancellationToken ct) =>
        (await Ok("lxc-info", ["-n", name, "-sH"], "Reading the container", ct)).Trim().ToLowerInvariant();

    LxcConfig ReadConfig(string name)
    {
        try { return LxcParser.Config(File.ReadAllLines(ConfigFile(name))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new LxcConfig(true, null, "", null); }
    }

    string ConfigFile(string name) => Path.Combine(LxcPath, name, "config");

    async Task<string> Ok(string file, IReadOnlyList<string> args, string what, CancellationToken ct)
    {
        CommandResult r;
        try { r = await run.RunAsync(file, args, ct: ct); }
        catch (Win32Exception) { throw new OperationException(Msg.F("The container tools (LXC) are not installed.")); }
        if (r.ExitCode == 0) return r.StdOut;
        throw new OperationException(Msg.F("{0} failed: {1}", what, LastLines(string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr)));
    }

    static string LastLines(string text) =>
        string.Join(" — ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(4));

    // The agent runs with UMask=0007: what LXC creates must stay reachable by the container's own users.
    static string[] WithUmask(string program, IEnumerable<string> args) => ["-c", "umask 022 && exec \"$@\"", "sh", program, .. args];

    // ---- Actions

    public async Task ActionAsync(string name, string action, CancellationToken ct = default)
    {
        if (LxcRules.ValidateName(name) is { } e) throw new OperationException(e);
        if (!LxcRules.Actions.Contains(action)) throw new OperationException(Msg.F("Unknown action."));
        if (!(await NamesAsync(ct)).Contains(name)) throw new OperationException(Msg.F("The container “{0}” does not exist.", name));
        switch (action)
        {
            case "start":
                // Not while its files are being restored or its configuration rewritten.
                await _configGate.WaitAsync(ct);
                try
                {
                    EnsureNotBusy(name);
                    await StartAsync(name, ct);
                }
                finally { _configGate.Release(); }
                break;
            // --nokill: a container that does not stop in time is left running, so that "Power off" stays the user's choice.
            case "shutdown":
                EnsureNotBusy(name);
                await Ok("lxc-stop", ["-n", name, "-t", "60", "--nokill"], "Shutting the container down", ct);
                break;
            case "stop":
                EnsureNotBusy(name);
                await Ok("lxc-stop", ["-n", name, "-k"], "Powering the container off", ct);
                break;
            case "remove":
                await Gated(async () =>
                {
                    await _configGate.WaitAsync();
                    try
                    {
                        EnsureNotBusy(name);
                        await RemoveAsync(name);
                    }
                    finally { _configGate.Release(); }
                });
                break;
        }
    }

    async Task StartAsync(string name, CancellationToken ct)
    {
        if (await StateAsync(name, ct) == "running") return;
        foreach (var m in ReadMounts(name)) await CheckMountAsync(m, ct);
        ForgetRefusal(name);
        var unit = "lxc@" + name + ".service";
        await run.RunAsync("systemctl", ["reset-failed", unit], ct: ct); // left over from an earlier failure; fails when there is none
        await Ok("systemctl", ["start", unit], "Starting the container", ct);
        // The unit is "started" as soon as lxc-start is launched: wait for the container itself.
        var wait = await run.RunAsync("lxc-wait", ["-n", name, "-s", "RUNNING", "-t", "20"], ct: ct);
        if (wait.ExitCode == 0 && await StateAsync(name, ct) == "running") return;
        if (Refusal(name) is { } reason) throw new OperationException(reason);
        var log = await run.RunAsync("journalctl", ["-u", unit, "-n", "15", "--no-pager", "-o", "cat"], ct: ct);
        throw new OperationException(Msg.F("{0} failed: {1}", "Starting the container", LastLines(log.StdOut)));
    }

    async Task Gated(Func<Task> action)
    {
        await _gate.WaitAsync();
        try { await action(); }
        finally { _gate.Release(); }
    }

    async Task RemoveAsync(string name)
    {
        var ct = CancellationToken.None; // a deletion is not abandoned halfway
        if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before deleting it."));
        var config = ReadConfig(name);
        // Only a dataset that has the exact shape UrsaNAS creates for this container is destroyed, never with -r.
        var dataset = config.Dataset is { } ds && IsOwnDataset(ds, name) ? ds : null;
        var snapshots = dataset is null ? null : await CheckDatasetRemovalAsync(dataset, ct);
        await Ok("lxc-destroy", ["-n", name], "Deleting the container", ct);
        // Nothing must be left that would start, or hold back, a later container of the same name.
        if (await UnitEnabledAsync(name, ct)) await run.RunAsync("systemctl", ["disable", Unit(name)], ct: ct);
        await RemoveDropInAsync(name, ct);
        await run.RunAsync("systemctl", ["reset-failed", Unit(name)], ct: ct);
        if (dataset is not null)
        {
            if (snapshots is null) return; // the dataset was already gone
            foreach (var s in snapshots)
                await Ok("zfs", ["destroy", dataset + "@" + s.Name], "Deleting the snapshot", ct);
            await Ok("zfs", ["destroy", dataset], "Deleting the container's dataset", ct);
        }
        else
        {
            // The snapshots of a container go with it; the folder around its files is only removed when it is empty.
            if (config.Managed && Directory.Exists(SnapshotsDir(config.RootFs))) await run.RunAsync("rm", ["-rf", "--", SnapshotsDir(config.RootFs)], ct: ct);
            if (OwnFolder(config.RootFs, name) is { } folder)
                try { Directory.Delete(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only when empty
        }
    }

    static bool IsOwnDataset(string dataset, string name)
    {
        var parts = dataset.Split('/');
        // pool/ursanas-lxc/name, or volume/ursanas-lxc/name when the container lives on a ZFS volume (a dataset of the pool).
        return parts.Length >= 3 && parts[^2] == Folder && parts[^1] == name
            && (parts.Length == 3 ? Rules.ValidatePoolName(parts[0]) : Rules.ValidateDatasetName(string.Join('/', parts[..^2]))) is null;
    }

    static string? OwnFolder(string rootfs, string name) =>
        rootfs.EndsWith("/" + name + "/rootfs", StringComparison.Ordinal) ? rootfs[..^"/rootfs".Length] : null;

    // ---- Creation

    public async Task CreateAsync(CreateLxcRequest r)
    {
        if (!HostPlatform.IsOfficial(cfg)) throw new OperationException(Msg.F("Containers are not supported on this processor architecture."));
        if (LxcRules.ValidateCreate(r) is { } e) throw new OperationException(e);
        await Gated(async () =>
        {
            // A restore and a creation never make the same container.
            await _configGate.WaitAsync();
            try
            {
                EnsureNotBusy(r.Name);
                _creating = r.Name;
            }
            finally { _configGate.Release(); }
            try { await CreateCoreAsync(r); }
            finally { _creating = null; }
        });
    }

    static string LinkFor(string? bridge, LxcStatus status)
    {
        if (string.IsNullOrEmpty(bridge))
            return status.Nat ? LxcRules.NatBridge : throw new OperationException(Msg.F("The private LXC network (lxcbr0) is not running on the NAS."));
        return status.Bridges.Contains(bridge) ? bridge : throw new OperationException(Msg.F("The network bridge “{0}” does not exist.", bridge));
    }

    /// <summary>The new folder of a container, named after it, in a folder of a share or of a mounted disk.</summary>
    string DiskFolderFor(string storageDir, string name)
    {
        // On a volume the containers go in its ursanas-lxc folder, not at its root: that folder is created here.
        if (Path.GetFileName(storageDir.TrimEnd('/')) == Folder && Path.GetDirectoryName(storageDir.TrimEnd('/'))?.Replace('\\', '/') is { Length: > 0 } volume)
        {
            var root = backup.ValidateFolder(volume);
            Directory.CreateDirectory(root + "/" + Folder);
        }
        var parent = backup.ValidateFolder(storageDir);
        var fs = Holding(parent, Mounts())?.FileSystem;
        if (fs is not null && !LxcRules.FileSystems.Contains(fs))
            throw new OperationException(Msg.F("A container needs a Linux file system (ext4, XFS or Btrfs); this folder is on {0}.", fs));
        var folder = parent + "/" + name;
        return Directory.Exists(folder) ? throw new OperationException(Msg.F("The folder “{0}” already exists.", folder)) : folder;
    }

    async Task CreateCoreAsync(CreateLxcRequest r)
    {
        // Creating downloads an image: it goes on even if the page that asked for it is closed.
        var ct = CancellationToken.None;
        var status = await StatusAsync(ct);
        if (status.State != LxcHostState.Ready) throw new OperationException(Msg.F("The container tools (LXC) are not installed."));
        if ((await NamesAsync(ct)).Contains(r.Name) || Directory.Exists(Path.Combine(LxcPath, r.Name)))
            throw new OperationException(Msg.F("A container named “{0}” already exists.", r.Name));

        var link = LinkFor(r.Bridge, status);
        if (!r.Privileged) ReserveIdRange();

        string? dataset = null, rootfs = null, ownFolder = null;
        var conf = Path.GetTempFileName();
        try
        {
            if (!string.IsNullOrEmpty(r.Pool))
            {
                (dataset, var mountPoint) = await CreateDatasetAsync(r.Pool, r.Name, ct);
                rootfs = mountPoint.TrimEnd('/') + "/rootfs";
                await PrepareFoldersAsync(rootfs, r.Privileged, ct);
            }
            else if (!string.IsNullOrEmpty(r.StorageDir))
            {
                var folder = DiskFolderFor(r.StorageDir, r.Name);
                ownFolder = folder;
                rootfs = folder + "/rootfs";
                await PrepareFoldersAsync(rootfs, r.Privileged, ct);
            }

            await File.WriteAllLinesAsync(conf, BuildConfig(ReadDefaultConf(), link, r.Privileged, NewMac()), ct);
            var args = new List<string> { "-n", r.Name, "-f", conf };
            if (rootfs is not null) args.AddRange(["-B", "dir", "--dir=" + rootfs]);
            args.AddRange(["-t", "download", "--", "-d", r.Distribution, "-r", r.Release, "-a", "amd64"]);
            string[] command = ["lxc-create", .. args];
            if (!r.Privileged)
            {
                await PrepareImageCacheAsync(ct);
                command = ["env", "LXC_CACHE_PATH=" + UnprivilegedCache, .. command];
            }
            try { await Ok("sh", WithUmask(command[0], command[1..]), "Creating the container", ct); }
            catch
            {
                await run.RunAsync("lxc-destroy", ["-n", r.Name], ct: ct);
                throw;
            }
            var markers = "\n" + LxcParser.ManagedMarker + "\n" + (dataset is null ? "" : $"{LxcParser.DatasetMarker} {dataset}\n");
            await File.AppendAllTextAsync(ConfigFile(r.Name), markers, ct);
        }
        catch
        {
            // Only what this creation made is removed: both the dataset and the folder did not exist before it.
            if (dataset is not null) await run.RunAsync("zfs", ["destroy", dataset], ct: ct);
            else if (ownFolder is not null)
                try { if (Directory.Exists(ownFolder)) Directory.Delete(ownFolder, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            try { File.Delete(conf); } catch (IOException) { }
        }
    }

    async Task<(string Dataset, string MountPoint)> CreateDatasetAsync(string pool, string name, CancellationToken ct)
    {
        var parent = pool + "/" + Folder;
        if ((await run.RunAsync("zfs", ["list", "-H", "-o", "name", parent], ct: ct)).ExitCode != 0)
            await Ok("sh", WithUmask("zfs", ["create", parent]), "Creating the dataset", ct);
        var dataset = parent + "/" + name;
        // Fails if the dataset exists: an existing one is never taken over.
        await Ok("sh", WithUmask("zfs", ["create", "-o", "acltype=posixacl", "-o", "xattr=sa", dataset]), "Creating the dataset", ct);
        var mountPoint = (await run.RunAsync("zfs", ["get", "-H", "-o", "value", "mountpoint", dataset], ct: ct)).StdOut.Trim();
        if (mountPoint.StartsWith('/')) return (dataset, mountPoint);
        await run.RunAsync("zfs", ["destroy", dataset], ct: ct);
        throw new OperationException(Msg.F("The dataset “{0}” is not mounted.", dataset));
    }

    /// <summary>Creates the folder of the container's files. The root of an unprivileged container must be able to reach it and own it.</summary>
    async Task PrepareFoldersAsync(string rootfs, bool privileged, CancellationToken ct)
    {
        Directory.CreateDirectory(rootfs);
        var folder = ParentOf(rootfs);
        var shared = ParentOf(folder);
        await Ok("chmod", ["0755", folder, rootfs], "Preparing the container folder", ct);
        if (Path.GetFileName(shared) == Folder) await Ok("chmod", ["0755", shared], "Preparing the container folder", ct);
        // Only the right to pass through is added to the folders above (disk root, pool root…): their content stays as private as before.
        var above = new List<string>();
        for (var d = ParentOf(folder); d.Length > 1 && Path.GetDirectoryName(d) is not null; d = ParentOf(d)) above.Add(d);
        if (above.Count > 0) await Ok("chmod", ["o+x", .. above], "Preparing the container folder", ct);
        if (!privileged) await Ok("chown", [$"{IdBase}:{IdBase}", rootfs], "Preparing the container folder", ct);
    }

    /// <summary>
    /// For an unprivileged container, the download template runs as the container's root: it cannot write to the system's image
    /// cache. It gets a cache of its own, so that privileged containers never use images from a folder this account can change.
    /// </summary>
    async Task PrepareImageCacheAsync(CancellationToken ct)
    {
        var cache = UnprivilegedCache;
        Directory.CreateDirectory(cache);
        await Ok("chmod", ["0755", cache], "Preparing the image cache", ct);
        await Ok("chown", [$"{IdBase}:{IdBase}", cache], "Preparing the image cache", ct);
    }

    // Always with "/", so that the tests also run on Windows.
    static string ParentOf(string path) => (Path.GetDirectoryName(path) ?? "").Replace('\\', '/');

    IReadOnlyList<string> ReadDefaultConf() =>
        File.Exists(DefaultConf) ? File.ReadAllLines(DefaultConf) : ["lxc.apparmor.profile = generated", "lxc.apparmor.allow_nesting = 1"];

    /// <summary>The distribution's default settings, with our network card and, for an unprivileged container, our ID range.</summary>
    public static IReadOnlyList<string> BuildConfig(IEnumerable<string> defaults, string link, bool privileged, string mac)
    {
        var lines = defaults.Where(l => !l.TrimStart().StartsWith("lxc.net.", StringComparison.Ordinal)
                                        && !l.TrimStart().StartsWith("lxc.idmap", StringComparison.Ordinal)).ToList();
        lines.AddRange(["lxc.net.0.type = veth", "lxc.net.0.link = " + link, "lxc.net.0.flags = up", "lxc.net.0.hwaddr = " + mac]);
        if (!privileged)
            lines.AddRange([$"lxc.idmap = u 0 {IdBase} {IdCount}", $"lxc.idmap = g 0 {IdBase} {IdCount}"]);
        return lines;
    }

    static string NewMac()
    {
        var b = RandomNumberGenerator.GetBytes(3);
        return $"00:16:3e:{b[0]:x2}:{b[1]:x2}:{b[2]:x2}";
    }

    /// <summary>Writes root's ID range in /etc/subuid and /etc/subgid, unless another account already uses a part of it.</summary>
    public void ReserveIdRange()
    {
        foreach (var file in new[] { SubUid, SubGid })
        {
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            var reserved = false;
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var f = line.Split(':');
                if (f.Length != 3 || !long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                    || !long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count)) continue;
                if (f[0] == "root" && start <= IdBase && start + count >= IdBase + IdCount) reserved = true;
                else if (start < IdBase + IdCount && start + count > IdBase)
                    throw new OperationException(Msg.F("The user ID range of unprivileged containers is already used by “{0}” in {1}.", f[0], file));
            }
            if (reserved) continue;
            if (Path.GetDirectoryName(file) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.AppendAllText(file, (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + $"root:{IdBase}:{IdCount}\n");
        }
    }
}
