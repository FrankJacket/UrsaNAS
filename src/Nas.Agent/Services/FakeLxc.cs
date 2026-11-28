namespace Nas.Agent.Services;

/// <summary>
/// Fake LXC (URSANAS_FAKE=1): a few containers that react to the lxc-* commands, to work on the interface without Linux. Their
/// configuration files are real ones, in a temporary folder that <see cref="LxcService"/> reads. Everything is forgotten at restart.
/// </summary>
sealed class FakeLxc
{
    readonly Dictionary<string, string> _states = new(StringComparer.Ordinal); // name → RUNNING or STOPPED
    readonly string _root;

    static CommandResult Ok(string output = "") => new(0, output, "");
    static CommandResult Fail(string err) => new(1, "", err);

    public FakeLxc(string root)
    {
        _root = root;
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Add("web", "RUNNING", LxcService.BuildConfig([], "br0", privileged: false, "00:16:3e:00:00:01"), root + "/web/rootfs");
        Add("test-alpine", "STOPPED", LxcService.BuildConfig([], "lxcbr0", privileged: false, "00:16:3e:00:00:02"), root + "/test-alpine/rootfs");
    }

    void Add(string name, string state, IEnumerable<string> config, string rootfs)
    {
        Directory.CreateDirectory(Path.Combine(_root, name));
        File.WriteAllLines(Path.Combine(_root, name, "config"), config.Append("lxc.rootfs.path = dir:" + rootfs));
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

    /// <summary>"systemctl start lxc@name.service".</summary>
    public CommandResult Systemctl(IReadOnlyList<string> a)
    {
        if (a[0] != "start") return Ok();
        var name = a[^1]["lxc@".Length..^".service".Length];
        if (!_states.ContainsKey(name)) return Fail("Unit not found");
        _states[name] = "RUNNING";
        return Ok();
    }
}
