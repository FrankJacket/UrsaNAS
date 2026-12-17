using System.Net;
using System.Net.Sockets;

namespace Nas.Web.Api;

/// <summary>
/// The API has its own port (<c>Api:Port</c>, 32080; 0 turns it off): it answers nowhere else, and that port serves nothing else.
/// It is off until an administrator turns it on in the system settings (setting <see cref="SettingName"/>); the port is only opened at start,
/// so changing the setting restarts the interface.
/// </summary>
public static class ApiHost
{
    public const int DefaultPort = 32080;
    public const string SettingName = "api.enabled";

    /// <summary>True when this run is actually listening on the API port.</summary>
    public static bool Listening { get; private set; }

    public static int Port(IConfiguration cfg) => cfg.GetValue("Api:Port", DefaultPort);

    /// <summary>Reads the setting straight from the database file, because the port is chosen before the services exist. Off when unknown.</summary>
    public static bool IsEnabled(string dbFile)
    {
        if (!File.Exists(dbFile)) return false;
        try
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbFile};Mode=ReadOnly");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Name=@n";
            cmd.Parameters.AddWithValue("@n", SettingName);
            return cmd.ExecuteScalar() as string == "1";
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return false; }
    }

    /// <summary>Adds the port to those of the interface. Taken by something else, only the API is unavailable.</summary>
    public static void Listen(WebApplicationBuilder b)
    {
        var port = Port(b.Configuration);
        if (port <= 0) return;
        var dbFile = Path.Combine(Path.GetFullPath(b.Configuration["DataDir"] ?? "data"), "ursanas.db");
        if (!IsEnabled(dbFile)) return;
        try
        {
            var probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            probe.Stop();
        }
        catch (SocketException e)
        {
            Console.Error.WriteLine($"warn: the API is off, port {port} cannot be used: {e.Message}");
            return;
        }
        b.WebHost.UseUrls((b.Configuration["urls"] ?? "http://localhost:5000") + $";http://0.0.0.0:{port}");
        Listening = true;
    }

    /// <summary>Stops the interface with a failure code so that systemd starts it again (<c>Restart=on-failure</c>) and the port follows the setting.</summary>
    public static void Restart(IHostApplicationLifetime lifetime)
    {
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }

    public static bool Allowed(int localPort, int apiPort, PathString path) => (localPort == apiPort) == path.StartsWithSegments("/api");

    public static void Separate(WebApplication app)
    {
        var port = Port(app.Configuration);
        app.Use((ctx, next) =>
        {
            if (Allowed(ctx.Connection.LocalPort, port, ctx.Request.Path)) return next(ctx);
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
    }
}
