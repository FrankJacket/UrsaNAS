using Microsoft.Extensions.Configuration;
using Nas.Agent.Services;
using Nas.Contracts;
using Xunit;

namespace Nas.Agent.Tests;

public class SystemSettingsTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-timesyncd-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    SystemSettingsService Make(ICommandRunner runner) =>
        new(runner, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["System:TimesyncdDir"] = _dir }).Build());

    static CommandResult Ok(string o = "") => new(0, o, "");

    /// <summary>A machine whose clock settings are the given ones, answering the commands the service sends.</summary>
    static FakeRunner Clock(string zone = "UTC", bool canNtp = true, bool ntp = true)
    {
        var r = new FakeRunner();
        r.Handler = c => c switch
        {
            { File: "timedatectl", Args: ["show", ..] } => Ok($"Timezone={zone}\nCanNTP={(canNtp ? "yes" : "no")}\nNTP={(ntp ? "yes" : "no")}\nNTPSynchronized={(ntp ? "yes" : "no")}\n"),
            { File: "timedatectl", Args: ["list-timezones", ..] } => Ok("UTC\nEurope/Paris\nAmerica/Toronto\n"),
            { File: "date" } => Ok("2026-12-06 10:30:00\n"),
            _ => Ok(),
        };
        return r;
    }

    [Fact]
    public void Parses_the_key_value_lines_of_timedatectl_show()
    {
        var d = SystemSettingsService.ParseShow("Timezone=America/Toronto\nNTP=yes\nEmpty=\nnoequalsign\n");
        Assert.Equal("America/Toronto", d["Timezone"]);
        Assert.Equal("yes", d["NTP"]);
        Assert.Equal("", d["Empty"]);
        Assert.False(d.ContainsKey("noequalsign"));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData("pool.ntp.org", "pool.ntp.org")]
    [InlineData("0.ca.pool.ntp.org, 1.ca.pool.ntp.org", "0.ca.pool.ntp.org 1.ca.pool.ntp.org")]
    [InlineData("192.168.1.1", "192.168.1.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void Accepts_time_server_names_and_addresses(string input, string expected) =>
        Assert.Equal(expected, SystemSettingsService.NormalizeServers(input));

    [Theory]
    [InlineData("bad_name")]
    [InlineData("-leading.example")]
    [InlineData("a;rm -rf")]
    [InlineData("pool.ntp.org\nNTP=evil")]
    public void Refuses_what_is_not_a_server_name(string input) =>
        Assert.Throws<OperationException>(() => SystemSettingsService.NormalizeServers(input));

    [Fact]
    public void Reads_the_servers_of_a_drop_in_file() =>
        Assert.Equal("a.example b.example", SystemSettingsService.ParseServers("# x\n[Time]\nNTP=a.example b.example\n"));

    [Fact]
    public async Task Reads_the_clock_state()
    {
        var s = Make(Clock("Europe/Paris", ntp: true));
        var t = await s.GetTimeAsync();
        Assert.Equal("Europe/Paris", t.TimeZone);
        Assert.True(t.NtpAvailable);
        Assert.True(t.NtpEnabled);
        Assert.True(t.NtpSynchronized);
        Assert.Equal(["America/Toronto", "Europe/Paris", "UTC"], t.TimeZones);
        Assert.Equal(new DateTime(2026, 12, 6, 10, 30, 0), t.LocalTime);
    }

    [Fact]
    public async Task Asks_for_each_property_with_its_own_option()
    {
        var runner = Clock();
        await Make(runner).GetTimeAsync();
        var show = runner.Calls.Single(c => c.File == "timedatectl" && c.Args[0] == "show");
        Assert.Equal(["show", "-p", "Timezone", "-p", "CanNTP", "-p", "NTP", "-p", "NTPSynchronized"], show.Args);
    }

    [Fact]
    public async Task Refuses_an_unknown_time_zone_without_touching_the_system()
    {
        var runner = Clock();
        await Assert.ThrowsAsync<OperationException>(() => Make(runner).SetTimeAsync(new SetTimeRequest("Mars/Olympus", true, "", null)));
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("set-timezone"));
    }

    [Fact]
    public async Task Changes_the_zone_only_when_it_differs()
    {
        var runner = Clock("UTC");
        await Make(runner).SetTimeAsync(new SetTimeRequest("UTC", true, "", null));
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("set-timezone"));

        await Make(runner).SetTimeAsync(new SetTimeRequest("Europe/Paris", true, "", null));
        Assert.Contains(runner.Calls, c => c.File == "timedatectl" && c.Args.SequenceEqual(["set-timezone", "Europe/Paris"]));
    }

    [Fact]
    public async Task Turns_ntp_off_and_sets_the_clock_by_hand()
    {
        var runner = Clock(ntp: true);
        await Make(runner).SetTimeAsync(new SetTimeRequest("UTC", false, "", new DateTime(2027, 1, 2, 3, 4, 5)));
        Assert.Contains(runner.Calls, c => c.File == "timedatectl" && c.Args.SequenceEqual(["set-ntp", "false"]));
        Assert.Contains(runner.Calls, c => c.File == "timedatectl" && c.Args.SequenceEqual(["set-time", "2027-01-02 03:04:05"]));
    }

    [Fact]
    public async Task Does_not_set_the_clock_when_none_is_given()
    {
        var runner = Clock(ntp: false);
        await Make(runner).SetTimeAsync(new SetTimeRequest("UTC", false, "", null));
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("set-time"));
    }

    [Fact]
    public async Task Ignores_a_manual_clock_while_ntp_is_on()
    {
        var runner = Clock(ntp: true);
        await Make(runner).SetTimeAsync(new SetTimeRequest("UTC", true, "", new DateTime(2027, 1, 2, 3, 4, 5)));
        Assert.DoesNotContain(runner.Calls, c => c.Args.Contains("set-time"));
    }

    [Fact]
    public async Task Refuses_ntp_when_the_server_cannot_do_it()
    {
        var runner = Clock(canNtp: false, ntp: false);
        await Assert.ThrowsAsync<OperationException>(() => Make(runner).SetTimeAsync(new SetTimeRequest("UTC", true, "", null)));
    }

    [Fact]
    public async Task Writes_and_removes_the_time_server_file()
    {
        var runner = Clock(ntp: true);
        var s = Make(runner);
        await s.SetTimeAsync(new SetTimeRequest("UTC", true, "a.example b.example", null));
        var file = Path.Combine(_dir, SystemSettingsService.DropInName);
        Assert.Equal("a.example b.example", SystemSettingsService.ParseServers(File.ReadAllText(file)));
        Assert.Contains(runner.Calls, c => c.File == "systemctl" && c.Args.SequenceEqual(["restart", "systemd-timesyncd"]));
        Assert.Equal("a.example b.example", (await s.GetTimeAsync()).NtpServer);

        await s.SetTimeAsync(new SetTimeRequest("UTC", true, "", null));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Reports_a_failing_timedatectl()
    {
        var runner = Clock();
        var inner = runner.Handler!;
        runner.Handler = c => c.Args.Contains("set-timezone") ? new CommandResult(1, "", "denied") : inner(c);
        var e = await Assert.ThrowsAsync<OperationException>(() => Make(runner).SetTimeAsync(new SetTimeRequest("Europe/Paris", true, "", null)));
        Assert.Contains("denied", e.Message);
    }

    // ---- SSH

    /// <summary>A machine with the given units installed (for example <c>ssh.service</c>) and the given ones enabled and running.</summary>
    static FakeRunner Machine(string[] installed, string[] on)
    {
        var r = new FakeRunner();
        r.Handler = c => c switch
        {
            { File: "systemctl", Args: ["cat", var u] } => installed.Contains(u) ? Ok() : new CommandResult(1, "", "No files found"),
            { File: "systemctl", Args: ["is-enabled", var u] } => Ok(on.Contains(u) ? "enabled\n" : "disabled\n"),
            { File: "systemctl", Args: ["is-active", var u] } => Ok(on.Contains(u) ? "active\n" : "inactive\n"),
            _ => Ok(),
        };
        return r;
    }

    [Fact]
    public async Task Ssh_missing_is_reported()
    {
        var s = Make(Machine([], []));
        Assert.Equal(new SshStatus(false, false, false), await s.GetSshAsync());
        await Assert.ThrowsAsync<OperationException>(() => s.SetSshAsync(true));
    }

    [Fact]
    public async Task Ssh_state_comes_from_the_service()
    {
        Assert.Equal(new SshStatus(true, true, true), await Make(Machine(["ssh.service"], ["ssh.service"])).GetSshAsync());
        Assert.Equal(new SshStatus(true, false, false), await Make(Machine(["ssh.service"], [])).GetSshAsync());
    }

    [Fact]
    public async Task Ssh_falls_back_to_the_sshd_name()
    {
        var runner = Machine(["sshd.service"], []);
        await Make(runner).SetSshAsync(true);
        Assert.Contains(runner.Calls, c => c.Args.SequenceEqual(["enable", "--now", "sshd.service"]));
        Assert.DoesNotContain(runner.Calls, c => c.Args is ["enable" or "disable", ..] && c.Args.Contains("ssh.service"));
    }

    [Fact]
    public async Task Ssh_with_a_socket_counts_the_socket_and_acts_on_both_units()
    {
        var runner = Machine(["ssh.service", "ssh.socket"], ["ssh.socket"]);
        var s = Make(runner);
        Assert.Equal(new SshStatus(true, true, true), await s.GetSshAsync());

        await s.SetSshAsync(true);
        var enable = runner.Calls.Where(c => c.Args is ["enable", ..]).Select(c => c.Args[^1]).ToList();
        Assert.Equal(["ssh.socket", "ssh.service"], enable);

        await s.SetSshAsync(false);
        var disable = runner.Calls.Where(c => c.Args is ["disable", ..]).Select(c => c.Args[^1]).ToList();
        Assert.Equal(["ssh.service", "ssh.socket"], disable);
    }

    // ---- Simulated mode

    [Fact]
    public async Task The_simulated_machine_keeps_what_was_set()
    {
        var s = Make(new FakeCommandRunner());
        var before = await s.GetTimeAsync();
        Assert.True(before.NtpEnabled);

        await s.SetTimeAsync(new SetTimeRequest("Europe/Paris", false, "", new DateTime(2030, 5, 6, 7, 8, 9)));
        var after = await s.GetTimeAsync();
        Assert.Equal("Europe/Paris", after.TimeZone);
        Assert.False(after.NtpEnabled);
        Assert.Equal(2030, after.LocalTime.Year);

        await s.SetSshAsync(false);
        Assert.Equal(new SshStatus(true, false, false), await s.GetSshAsync());
        await s.SetSshAsync(true);
        Assert.Equal(new SshStatus(true, true, true), await s.GetSshAsync());
    }
}
