using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>What UrsaNAS reads in the configuration file of a container.</summary>
public sealed record LxcConfig(bool Privileged, string? Link, string RootFs, string? Dataset);

public static class LxcParser
{
    /// <summary>The comment that records the ZFS dataset UrsaNAS created for a container. LXC ignores it.</summary>
    public const string DatasetMarker = "# ursanas.dataset =";

    public static LxcConfig Config(IEnumerable<string> lines)
    {
        var mapped = false;
        string? link = null, dataset = null;
        var rootfs = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith(DatasetMarker, StringComparison.Ordinal)) { dataset = line[DatasetMarker.Length..].Trim(); continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0 || line[0] == '#') continue;
            var (key, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            if (key == "lxc.idmap") mapped = true;
            else if (key == "lxc.net.0.link") link = value;
            else if (key == "lxc.rootfs.path") rootfs = value[(value.IndexOf(':') + 1)..]; // "dir:/path" or "/path"
        }
        return new LxcConfig(!mapped, link, rootfs, dataset);
    }

    /// <summary>Output of <c>lxc-info -iH</c>: one address per line. Link-local addresses are left out.</summary>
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
public sealed class LxcService(ICommandRunner run, VmService vm, BackupService backup, ILxcImageSource images, IConfiguration cfg)
{
    /// <summary>First host user ID given to the root of unprivileged containers. They all share this range.</summary>
    public const int IdBase = 1_000_000;
    public const int IdCount = 65_536;
    /// <summary>Folder UrsaNAS creates on a mounted disk, and dataset it creates in a ZFS pool.</summary>
    public const string Folder = "ursanas-lxc";

    readonly SemaphoreSlim _gate = new(1, 1); // creations and deletions; starting and stopping do not wait for a download

    bool Fake => cfg["URSANAS_FAKE"] == "1";
    public static string FakeRoot => Path.Combine(Path.GetTempPath(), "ursanas-fake-lxc").Replace((char)92, (char)47);
    public string LxcPath => cfg["Lxc:Path"] ?? (Fake ? FakeRoot : "/var/lib/lxc");
    string DefaultConf => cfg["Lxc:DefaultConf"] ?? "/etc/lxc/default.conf";
    string SubUid => cfg["Lxc:SubUid"] ?? (Fake ? Path.Combine(FakeRoot, ".subuid") : "/etc/subuid");
    string SubGid => cfg["Lxc:SubGid"] ?? (Fake ? Path.Combine(FakeRoot, ".subgid") : "/etc/subgid");
    string NetDir => cfg["Vm:NetDir"] ?? "/sys/class/net";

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
            var bridge = c.Link is null ? null : c.Link == LxcRules.NatBridge ? "" : c.Link;
            list.Add(new LxcContainer(name, state, c.Privileged, bridge, addresses, c.RootFs, c.Dataset));
        }
        return list;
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
            case "start": await StartAsync(name, ct); break;
            // --nokill: a container that does not stop in time is left running, so that "Power off" stays the user's choice.
            case "shutdown": await Ok("lxc-stop", ["-n", name, "-t", "60", "--nokill"], "Shutting the container down", ct); break;
            case "stop": await Ok("lxc-stop", ["-n", name, "-k"], "Powering the container off", ct); break;
            case "remove": await Gated(() => RemoveAsync(name)); break;
        }
    }

    async Task StartAsync(string name, CancellationToken ct)
    {
        if (await StateAsync(name, ct) == "running") return;
        var unit = "lxc@" + name + ".service";
        await run.RunAsync("systemctl", ["reset-failed", unit], ct: ct); // left over from an earlier failure; fails when there is none
        await Ok("systemctl", ["start", unit], "Starting the container", ct);
        // The unit is "started" as soon as lxc-start is launched: wait for the container itself.
        var wait = await run.RunAsync("lxc-wait", ["-n", name, "-s", "RUNNING", "-t", "20"], ct: ct);
        if (wait.ExitCode == 0 && await StateAsync(name, ct) == "running") return;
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
        await Ok("lxc-destroy", ["-n", name], "Deleting the container", ct);
        await run.RunAsync("systemctl", ["reset-failed", "lxc@" + name + ".service"], ct: ct);
        // Only a dataset that has the exact shape UrsaNAS creates for this container is destroyed, without -r.
        if (config.Dataset is { } ds && IsOwnDataset(ds, name))
            await Ok("zfs", ["destroy", ds], "Deleting the container's dataset", ct);
        else if (OwnFolder(config.RootFs, name) is { } folder)
            try { Directory.Delete(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only when empty
    }

    static bool IsOwnDataset(string dataset, string name)
    {
        var parts = dataset.Split('/');
        return parts.Length == 3 && Rules.ValidatePoolName(parts[0]) is null && parts[1] == Folder && parts[2] == name;
    }

    static string? OwnFolder(string rootfs, string name) =>
        rootfs.EndsWith("/" + Folder + "/" + name + "/rootfs", StringComparison.Ordinal) ? rootfs[..^"/rootfs".Length] : null;

    // ---- Creation

    public async Task CreateAsync(CreateLxcRequest r)
    {
        if (!HostPlatform.IsOfficial(cfg)) throw new OperationException(Msg.F("Containers are not supported on this processor architecture."));
        if (LxcRules.ValidateCreate(r) is { } e) throw new OperationException(e);
        await Gated(() => CreateCoreAsync(r));
    }

    async Task CreateCoreAsync(CreateLxcRequest r)
    {
        // Creating downloads an image: it goes on even if the page that asked for it is closed.
        var ct = CancellationToken.None;
        var status = await StatusAsync(ct);
        if (status.State != LxcHostState.Ready) throw new OperationException(Msg.F("The container tools (LXC) are not installed."));
        if ((await NamesAsync(ct)).Contains(r.Name) || Directory.Exists(Path.Combine(LxcPath, r.Name)))
            throw new OperationException(Msg.F("A container named “{0}” already exists.", r.Name));

        string link;
        if (string.IsNullOrEmpty(r.Bridge))
        {
            if (!status.Nat) throw new OperationException(Msg.F("The private LXC network (lxcbr0) is not running on the NAS."));
            link = LxcRules.NatBridge;
        }
        else
        {
            if (!status.Bridges.Contains(r.Bridge)) throw new OperationException(Msg.F("The network bridge “{0}” does not exist.", r.Bridge));
            link = r.Bridge;
        }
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
                var disk = backup.ValidateTarget(r.StorageDir);
                var fs = backup.ListTargets().FirstOrDefault(t => t.Dir == disk)?.FileSystem;
                if (fs is not null && !LxcRules.FileSystems.Contains(fs))
                    throw new OperationException(Msg.F("A container needs a Linux file system (ext4, XFS or Btrfs); this disk is {0}.", fs));
                var folder = disk.TrimEnd('/') + "/" + Folder + "/" + r.Name;
                if (Directory.Exists(folder)) throw new OperationException(Msg.F("The folder “{0}” already exists.", folder));
                ownFolder = folder;
                rootfs = folder + "/rootfs";
                await PrepareFoldersAsync(rootfs, r.Privileged, ct);
            }

            await File.WriteAllLinesAsync(conf, BuildConfig(ReadDefaultConf(), link, r.Privileged, NewMac()), ct);
            var args = new List<string> { "-n", r.Name, "-f", conf };
            if (rootfs is not null) args.AddRange(["-B", "dir", "--dir=" + rootfs]);
            args.AddRange(["-t", "download", "--", "-d", r.Distribution, "-r", r.Release, "-a", "amd64"]);
            try { await Ok("sh", WithUmask("lxc-create", args), "Creating the container", ct); }
            catch
            {
                await run.RunAsync("lxc-destroy", ["-n", r.Name], ct: ct);
                throw;
            }
            if (dataset is not null) await File.AppendAllTextAsync(ConfigFile(r.Name), $"\n{LxcParser.DatasetMarker} {dataset}\n", ct);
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
