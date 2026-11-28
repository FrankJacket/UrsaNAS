namespace Nas.Agent.Services;

/// <summary>
/// Fake LXC (URSANAS_FAKE=1): a few containers that react to the lxc-* commands, to work on the interface without Linux. Their
/// configuration files are real ones, in a temporary folder that <see cref="LxcService"/> reads. Everything is forgotten at restart.
/// </summary>
sealed class FakeLxc
{
    readonly Dictionary<string, string> _states = new(StringComparer.Ordinal); // name → RUNNING or STOPPED
    readonly string _root;
    readonly HashSet<string> _enabled = new(StringComparer.Ordinal); // units started at boot

    readonly List<(string FullName, long Created)> _snapshots = []; // oldest first

    static CommandResult Ok(string output = "") => new(0, output, "");
    static CommandResult Fail(string err) => new(1, "", err);

    public FakeLxc(string root)
    {
        _root = root;
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Marked as created by UrsaNAS, so that their settings can be tried; a new one gets the marker from LxcService.
        Add("web", "RUNNING", LxcService.BuildConfig([], "br0", privileged: false, "00:16:3e:00:00:01").Append(LxcParser.ManagedMarker), root + "/web/rootfs");
        Add("test-alpine", "STOPPED", LxcService.BuildConfig([], "lxcbr0", privileged: false, "00:16:3e:00:00:02").Append(LxcParser.ManagedMarker), root + "/test-alpine/rootfs");
    }

    void Add(string name, string state, IEnumerable<string> config, string rootfs)
    {
        Directory.CreateDirectory(Path.Combine(_root, name));
        File.WriteAllLines(Path.Combine(_root, name, "config"), config.Append("lxc.rootfs.path = dir:" + rootfs));
        // A container created on a disk of the fake NAS has a folder that does not exist on this machine.
        if (rootfs.StartsWith(_root, StringComparison.Ordinal))
        {
            Directory.CreateDirectory(rootfs + "/etc");
            File.WriteAllText(rootfs + "/etc/os-release", "ID=debian\nVERSION_CODENAME=trixie\n");
        }
        _states[name] = state;
    }

    static string Value(IReadOnlyList<string> a, string option) => a[a.ToList().IndexOf(option) + 1];

    CommandResult Existing(IReadOnlyList<string> a, Func<string, CommandResult> then)
    {
        var name = Value(a, "-n");
        return _states.ContainsKey(name) ? then(name) : Fail($"{name} doesn't exist");
    }

    public CommandResult Run(string command, IReadOnlyList<string> a) => command switch
    {
        "lxc-ls" when a.Contains("--version") => Ok("6.0.4\n"),
        "lxc-ls" => Ok(string.Concat(_states.Keys.Order(StringComparer.Ordinal).Select(n => n + "\n"))),
        "lxc-info" => Existing(a, n => a.Contains("-sH") ? Ok(_states[n] + "\n")
            : Ok(_states[n] == "RUNNING" ? $"10.0.3.{10 + _states.Keys.Order(StringComparer.Ordinal).ToList().IndexOf(n)}\nfe80::216:3eff:fe00:1\n" : "")),
        // A processor 5 % busy.
        "lxc-cgroup" => Existing(a, _ => Ok(a[^1] switch
        {
            "cpu.stat" => $"usage_usec {Environment.TickCount64 * 50}\n",
            "memory.current" => "268435456\n",
            _ => "inactive_file 33554432\n",
        })),
        "lxc-stop" => Existing(a, n => { _states[n] = "STOPPED"; return Ok(); }),
        "lxc-wait" => Existing(a, n => _states[n] == "RUNNING" ? Ok() : Fail("timeout")),
        "lxc-destroy" => Existing(a, n =>
        {
            _states.Remove(n);
            try { Directory.Delete(Path.Combine(_root, n), true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return Ok();
        }),
        "lxc-create" => Create(a),
        _ => Ok(),
    };

    CommandResult Create(IReadOnlyList<string> a)
    {
        var name = Value(a, "-n");
        if (_states.ContainsKey(name)) return Fail($"Container {name} already exists");
        var dir = a.FirstOrDefault(x => x.StartsWith("--dir=", StringComparison.Ordinal))?["--dir=".Length..];
        Add(name, "STOPPED", File.ReadAllLines(Value(a, "-f")), dir ?? _root + "/" + name + "/rootfs");
        return Ok();
    }

    /// <summary>The snapshot commands of zfs on the datasets of containers.</summary>
    public static bool IsSnapshotCommand(IReadOnlyList<string> a) =>
        a.Count > 1 && a[^1].Contains("/" + LxcService.Folder + "/", StringComparison.Ordinal)
        && (a[0] is "snapshot" or "rollback" || a[0] == "destroy" && a[^1].Contains('@') || a[0] == "list" && a.Contains("snapshot"));

    public CommandResult Zfs(IReadOnlyList<string> a)
    {
        var target = a[^1];
        if (a[0] == "list")
            return Ok(string.Concat(_snapshots.Where(s => s.FullName.StartsWith(target + "@", StringComparison.Ordinal))
                .Select(s => $"{s.FullName}\t65536\t{s.Created}\t0\t-\n")));
        var index = _snapshots.FindIndex(s => s.FullName == target);
        if (a[0] == "snapshot")
        {
            if (index >= 0) return Fail("dataset already exists");
            _snapshots.Add((target, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            return Ok();
        }
        if (index < 0) return Fail("dataset does not exist");
        if (a[0] == "destroy") _snapshots.RemoveAt(index);
        else
        {
            // rollback: the more recent snapshots of the same dataset go away, and only with -r.
            var dataset = target[..(target.IndexOf('@') + 1)];
            bool Newer((string FullName, long Created) s) => _snapshots.IndexOf(s) > index && s.FullName.StartsWith(dataset, StringComparison.Ordinal);
            var newer = _snapshots.Where(Newer).ToList();
            if (newer.Count > 0 && !a.Contains("-r")) return Fail("more recent snapshots or bookmarks exist");
            foreach (var s in newer) _snapshots.Remove(s);
        }
        return Ok();
    }

    /// <summary>"systemctl start lxc@name.service", and the start at boot (is-enabled, enable, disable).</summary>
    public CommandResult Systemctl(IReadOnlyList<string> a)
    {
        if (a[0] == "is-enabled") return _enabled.Contains(a[^1]) ? Ok("enabled\n") : new(1, "disabled\n", "");
        if (a[0] == "enable") _enabled.Add(a[^1]);
        if (a[0] == "disable") _enabled.Remove(a[^1]);
        if (a[0] != "start") return Ok();
        var name = a[^1]["lxc@".Length..^".service".Length];
        if (!_states.ContainsKey(name)) return Fail("Unit not found");
        _states[name] = "RUNNING";
        return Ok();
    }
}
