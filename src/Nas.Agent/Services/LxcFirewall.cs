using System.ComponentModel;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// Lets the traffic of the private LXC network through the FORWARD chain. Docker can set this chain to drop everything, which would cut
/// the containers off. The rules do not survive a restart of the machine (or of the firewall), so they are checked again regularly.
/// </summary>
public sealed class LxcFirewall(ICommandRunner run, IConfiguration cfg, ILogger<LxcFirewall> log) : BackgroundService
{
    string NetDir => cfg["Vm:NetDir"] ?? "/sys/class/net";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (cfg["URSANAS_FAKE"] == "1" || !OperatingSystem.IsLinux()) return;
        var failed = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            do
            {
                try { await EnsureAsync(ct); failed = false; }
                catch (Exception e) when (e is OperationException or Win32Exception)
                {
                    if (!failed) log.LogWarning("The firewall rules of the LXC network could not be set: {Message}", e.Message);
                    failed = true;
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Adds the missing rules; does nothing while the LXC network does not exist.</summary>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(Path.Combine(NetDir, LxcRules.NatBridge))) return;
        // DOCKER-USER is the chain Docker leaves to others, and it is read before Docker's own rules.
        var chain = (await run.RunAsync("iptables", ["-w", "-S", "DOCKER-USER"], ct: ct)).ExitCode == 0 ? "DOCKER-USER" : "FORWARD";
        foreach (var direction in new[] { "-i", "-o" })
        {
            string[] rule = [chain, direction, LxcRules.NatBridge, "-j", "ACCEPT"];
            if ((await run.RunAsync("iptables", ["-w", "-C", .. rule], ct: ct)).ExitCode == 0) continue;
            var r = await run.RunAsync("iptables", ["-w", "-I", .. rule], ct: ct);
            if (r.ExitCode != 0) throw new OperationException(r.StdErr.Trim());
        }
    }
}
