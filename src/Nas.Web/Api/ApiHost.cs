using System.Net;
using System.Net.Sockets;

namespace Nas.Web.Api;

/// <summary>
/// The API has its own port (<c>Api:Port</c>, 32080; 0 turns it off): it answers nowhere else, and that port serves nothing else.
/// </summary>
public static class ApiHost
{
    public const int DefaultPort = 32080;

    public static int Port(IConfiguration cfg) => cfg.GetValue("Api:Port", DefaultPort);

    /// <summary>Adds the port to those of the interface. Taken by something else, only the API is unavailable.</summary>
    public static void Listen(WebApplicationBuilder b)
    {
        var port = Port(b.Configuration);
        if (port <= 0) return;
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
