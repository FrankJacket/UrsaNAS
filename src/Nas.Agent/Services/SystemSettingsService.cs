using System.Globalization;
using System.Text.RegularExpressions;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// Clock and remote access settings of the machine: time zone, NTP, current date and time, and the SSH server.
/// Everything goes through <c>timedatectl</c> and <c>systemctl</c>, so the fake runner can stand in for them.
/// </summary>
public partial class SystemSettingsService(ICommandRunner run, IConfiguration cfg)
{
    /// <summary>File written by UrsaNAS in the systemd-timesyncd drop-in folder; it only holds the chosen servers.</summary>
    public const string DropInName = "ursanas.conf";
    const string TimesyncdUnit = "systemd-timesyncd";
    const string DateFormat = "yyyy-MM-dd HH:mm:ss";

    bool Fake => cfg["URSANAS_FAKE"] == "1";

    string DropInDir => cfg["System:TimesyncdDir"]
        ?? (Fake ? Path.Combine(Path.GetTempPath(), "ursanas-fake-timesyncd") : "/etc/systemd/timesyncd.conf.d");

    // ---- Time

    public async Task<TimeStatus> GetTimeAsync(CancellationToken ct = default)
    {
        // One -p per property: timedatectl show answers nothing at all to a comma-separated list (seen on Debian 13).
        var show = ParseShow((await run.RunAsync("timedatectl", ["show", "-p", "Timezone", "-p", "CanNTP", "-p", "NTP", "-p", "NTPSynchronized"], ct: ct)).StdOut);
        var zones = await ListZonesAsync(ct);
        return new TimeStatus(
            show.GetValueOrDefault("Timezone", "UTC"), zones,
            show.GetValueOrDefault("CanNTP") == "yes", show.GetValueOrDefault("NTP") == "yes", show.GetValueOrDefault("NTPSynchronized") == "yes",
            ReadServers(), await LocalNowAsync(ct));
    }

    public async Task SetTimeAsync(SetTimeRequest r, CancellationToken ct = default)
    {
        var zones = await ListZonesAsync(ct);
        if (!zones.Contains(r.TimeZone, StringComparer.Ordinal)) throw new OperationException(Msg.F("Unknown time zone “{0}”.", r.TimeZone));
        var servers = NormalizeServers(r.NtpServer);
        var current = await GetTimeAsync(ct);
        if (r.NtpEnabled && !current.NtpAvailable)
            throw new OperationException(Msg.F("{0} is not installed on this server.", "NTP"));
        if (!r.NtpEnabled && r.LocalTime is { } manual && manual.Year is < 2000 or > 2100)
            throw new OperationException(Msg.F("The date must be between the years {0} and {1}.", 2000, 2100));

        if (current.TimeZone != r.TimeZone)
        {
            Check(await run.RunAsync("timedatectl", ["set-timezone", r.TimeZone], ct: ct), "Changing the time zone");
            TimeZoneInfo.ClearCachedData(); // .NET reads the zone once per process: local times of the agent follow the new one
        }

        var serversChanged = servers != current.NtpServer;
        if (serversChanged) WriteServers(servers);
        if (current.NtpAvailable)
        {
            if (current.NtpEnabled != r.NtpEnabled)
                Check(await run.RunAsync("timedatectl", ["set-ntp", r.NtpEnabled ? "true" : "false"], ct: ct), "Changing the time synchronization");
            if (serversChanged && r.NtpEnabled) await run.RunAsync("systemctl", ["restart", TimesyncdUnit], ct: ct); // not essential: the next start reads it too
        }

        // timedatectl refuses to set the clock while NTP is on; a manual date only makes sense without it.
        if (!r.NtpEnabled && r.LocalTime is { } t)
            Check(await run.RunAsync("timedatectl", ["set-time", t.ToString(DateFormat, CultureInfo.InvariantCulture)], ct: ct), "Setting the date and time");
    }

    async Task<IReadOnlyList<string>> ListZonesAsync(CancellationToken ct)
    {
        var r = await run.RunAsync("timedatectl", ["list-timezones", "--no-pager"], ct: ct);
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToList();
    }

    async Task<DateTime> LocalNowAsync(CancellationToken ct)
    {
        // Asked of the system rather than read from the process: .NET keeps the zone it saw at startup.
        var r = await run.RunAsync("date", ["+%Y-%m-%d %H:%M:%S"], ct: ct);
        return r.ExitCode == 0 && DateTime.TryParseExact(r.StdOut.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : DateTime.Now;
    }

    /// <summary>The <c>key=value</c> lines of <c>timedatectl show</c>.</summary>
    public static Dictionary<string, string> ParseShow(string output)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.IndexOf('=') is var i and > 0) d[line[..i]] = line[(i + 1)..];
        return d;
    }

    /// <summary>One or several host names or addresses separated by spaces; empty is allowed (system defaults).</summary>
    public static string NormalizeServers(string? input)
    {
        var parts = (input ?? "").Split([' ', ',', ';', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
            if (!ServerName().IsMatch(p)) throw new OperationException(Msg.F("“{0}” is not a valid time server name or address.", p));
        return string.Join(' ', parts);
    }

    [GeneratedRegex(@"^(?=.{1,253}$)[A-Za-z0-9]([A-Za-z0-9.\-]*[A-Za-z0-9])?$|^[0-9A-Fa-f:]+$")]
    private static partial Regex ServerName();

    /// <summary>The servers written in a drop-in file (<c>NTP=a b c</c> under <c>[Time]</c>), empty when none.</summary>
    public static string ParseServers(string conf)
    {
        foreach (var line in conf.Split('\n', StringSplitOptions.TrimEntries))
            if (line.StartsWith("NTP=", StringComparison.Ordinal)) return line[4..].Trim();
        return "";
    }

    string ReadServers()
    {
        var file = Path.Combine(DropInDir, DropInName);
        return File.Exists(file) ? ParseServers(File.ReadAllText(file)) : "";
    }

    void WriteServers(string servers)
    {
        var file = Path.Combine(DropInDir, DropInName);
        if (servers.Length == 0) { File.Delete(file); return; }
        Directory.CreateDirectory(DropInDir);
        File.WriteAllText(file, $"# Written by UrsaNAS. Do not edit by hand: this file is rewritten at each change.\n[Time]\nNTP={servers}\n");
    }

    // ---- SSH

    /// <summary>Debian and Ubuntu call the service <c>ssh</c>, other distributions <c>sshd</c>.</summary>
    static readonly string[] SshServices = ["ssh", "sshd"];

    /// <summary>The units to act on: the service, plus its socket when systemd starts the server on demand (Ubuntu 22.10 and later).</summary>
    async Task<List<string>> SshUnitsAsync(CancellationToken ct)
    {
        foreach (var name in SshServices)
        {
            if ((await run.RunAsync("systemctl", ["cat", name + ".service"], ct: ct)).ExitCode != 0) continue;
            var units = new List<string> { name + ".service" };
            if ((await run.RunAsync("systemctl", ["cat", name + ".socket"], ct: ct)).ExitCode == 0) units.Add(name + ".socket");
            return units;
        }
        return [];
    }

    public async Task<SshStatus> GetSshAsync(CancellationToken ct = default)
    {
        var units = await SshUnitsAsync(ct);
        if (units.Count == 0) return new SshStatus(false, false, false);
        bool enabled = false, active = false;
        foreach (var u in units)
        {
            enabled |= (await run.RunAsync("systemctl", ["is-enabled", u], ct: ct)).StdOut.Trim() == "enabled";
            active |= (await run.RunAsync("systemctl", ["is-active", u], ct: ct)).StdOut.Trim() == "active";
        }
        return new SshStatus(true, enabled, active);
    }

    public async Task SetSshAsync(bool enabled, CancellationToken ct = default)
    {
        var units = await SshUnitsAsync(ct);
        if (units.Count == 0) throw new OperationException(Msg.F("{0} is not installed on this server.", "SSH"));
        // The socket goes first when enabling (it is what listens) and last when disabling, so nothing is left listening.
        foreach (var u in enabled ? units.AsEnumerable().Reverse() : units)
            Check(await run.RunAsync("systemctl", [enabled ? "enable" : "disable", "--now", u], ct: ct), "Changing the SSH service");
    }

    static void Check(CommandResult r, string what)
    {
        if (r.ExitCode == 0) return;
        var detail = (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim();
        throw new OperationException(detail.Length > 0 ? Msg.F("{0} failed ({1}): {2}", what, r.ExitCode, detail) : Msg.F("{0} failed ({1})", what, r.ExitCode));
    }
}
