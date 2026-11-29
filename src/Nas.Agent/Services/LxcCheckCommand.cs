using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nas.Agent.Services;

/// <summary>
/// "Nas.Agent lxc-check pre-start|start-host", run by LXC while it starts a container. It does not need the agent service,
/// which may not be running yet at boot: it only builds what the checks need, and starts nothing.
/// </summary>
public static class LxcCheckCommand
{
    public const string Verb = "lxc-check";

    /// <param name="args">The verb and the phase. LXC may add arguments of its own after them.</param>
    /// <returns>The exit code: anything but 0 stops the start of the container.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var cfg = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddEnvironmentVariables()
                .Build();
            var run = new ProcessCommandRunner();
            var users = new UserService(run);
            var acl = new AclService(run, users, new GroupService(run, users), cfg);
            var backup = new BackupService(run, acl, cfg, NullLogger<BackupService>.Instance, new NoLifetime());
            var lxc = new LxcService(run, new VmService(run, acl, backup, cfg), backup, new LxcImageCatalog(), cfg, acl, new LxcArchiver());

            var name = Environment.GetEnvironmentVariable("LXC_NAME") ?? "";
            int? pid = int.TryParse(Environment.GetEnvironmentVariable("LXC_PID"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
            // A check that hangs, on a disk that no longer answers for instance, refuses the start.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await lxc.CheckStartAsync(name, args.Length > 1 ? args[1] : "", pid, limit.Token) ? 0 : 1;
        }
        catch (Exception e)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return 1;
        }
    }

    sealed class NoLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
