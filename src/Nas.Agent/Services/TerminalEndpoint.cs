using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// Terminal sur la machine : un shell root sur un pseudo-terminal, relié à un WebSocket. Les trames binaires sont les octets du terminal
/// (dans les deux sens) ; une trame texte <c>{"type":"resize","cols":80,"rows":24}</c> redimensionne le terminal.
/// Seule l'interface web (groupe ursanas, socket local) peut l'atteindre, et elle exige un administrateur connecté.
/// </summary>
public static class TerminalEndpoint
{
    public static Task<IResult> HandleAsync(HttpContext ctx, IConfiguration cfg) =>
        RunAsync(ctx, cfg, File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh", ["-l"], Directory.Exists("/root") ? "/root" : "/",
            new Dictionary<string, string> { ["HOME"] = "/root", ["USER"] = "root", ["LOGNAME"] = "root", ["SHELL"] = "/bin/bash" });

    /// <summary>A root shell inside a running LXC container (lxc-attach), with an environment of its own.</summary>
    public static Task<IResult> HandleContainerAsync(string name, HttpContext ctx, IConfiguration cfg) =>
        LxcRules.IsName(name)
            ? RunAsync(ctx, cfg, "lxc-attach", ContainerShellArgs(name), "/", new Dictionary<string, string>())
            : Task.FromResult(Results.BadRequest());

    public static string[] ContainerShellArgs(string name) =>
    [
        "-n", name, "--clear-env", "-v", "TERM=xterm-256color", "-v", "HOME=/root",
        "-v", "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        "--", "/bin/sh", "-c", "cd /root 2>/dev/null; command -v bash >/dev/null && exec bash -l; exec sh -l",
    ];

    /// <summary>A shell inside a running Docker container (docker exec), as the user the image runs as.</summary>
    public static async Task<IResult> HandleDockerAsync(string name, HttpContext ctx, IConfiguration cfg)
    {
        if (Rules.ValidateDockerName(name) is not null) return Results.BadRequest();
        var session = Guid.NewGuid().ToString("N");
        try
        {
            return await RunAsync(ctx, cfg, cfg["Docker:Binary"] ?? "docker", DockerShellArgs(name, session), "/", new Dictionary<string, string>());
        }
        // Stopping docker exec does not stop what it started in the container.
        finally { if (OperatingSystem.IsLinux()) HangUp(MarkedProcesses("/proc", SessionMark(session))); }
    }

    /// <summary>The variable that marks the processes of one terminal: those started from its shell inherit it.</summary>
    public static string SessionMark(string session) => "URSANAS_TERMINAL=" + session;

    // bash when the image has it. An image without any shell shows Docker's own message in the terminal.
    public static string[] DockerShellArgs(string name, string session) =>
    [
        "exec", "-i", "-t", "-e", "TERM=xterm-256color", "-e", SessionMark(session), name,
        "/bin/sh", "-c", "command -v bash >/dev/null 2>&1 && exec bash; exec sh",
    ];

    /// <summary>The processes of the NAS, containers included, that have this variable in their environment.</summary>
    public static IReadOnlyList<int> MarkedProcesses(string proc, string mark)
    {
        var wanted = Encoding.UTF8.GetBytes("\0" + mark + "\0");
        var found = new List<int>();
        foreach (var folder in Directory.EnumerateDirectories(proc))
        {
            if (!int.TryParse(Path.GetFileName(folder), out var pid) || pid <= 1) continue;
            try
            {
                // Variables end with a zero byte; one more in front, and only a whole variable matches.
                byte[] environment = [0, .. File.ReadAllBytes(Path.Combine(folder, "environ"))];
                if (environment.AsSpan().IndexOf(wanted) >= 0) found.Add(pid);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // ended meanwhile
        }
        return found;
    }

    const int SIGHUP = 1;

    [DllImport("libc")] static extern int kill(int pid, int signal);

    // What a terminal sends when it is closed: the shell and its commands end, those started with nohup go on.
    static void HangUp(IEnumerable<int> processes)
    {
        foreach (var pid in processes) kill(pid, SIGHUP);
    }

    static async Task<IResult> RunAsync(HttpContext ctx, IConfiguration cfg, string program, string[] args, string workDir, Dictionary<string, string> env)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) return Results.BadRequest();
        if (!OperatingSystem.IsLinux() || cfg["URSANAS_FAKE"] == "1")
            return Results.Problem("The terminal is only available on the NAS itself.", statusCode: StatusCodes.Status501NotImplemented);

        int.TryParse(ctx.Request.Query["cols"], out var cols);
        int.TryParse(ctx.Request.Query["rows"], out var rows);
        using var session = PtySession.Start(program, args, cols > 0 ? cols : 80, rows > 0 ? rows : 24, workDir, env);
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);

        var fromBrowser = Task.Run(async () =>
        {
            var buf = new byte[16 * 1024];
            while (ws.State == WebSocketState.Open)
            {
                var msg = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    msg.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    if (TryParseResize(msg.ToArray(), out var c, out var rw)) session.Resize(c, rw);
                }
                else
                {
                    await session.Input.WriteAsync(msg.GetBuffer().AsMemory(0, (int)msg.Length), cts.Token);
                    await session.Input.FlushAsync(cts.Token);
                }
            }
        }, cts.Token);

        var toBrowser = Task.Run(async () =>
        {
            var buf = new byte[16 * 1024];
            while (true)
            {
                int n;
                try { n = await session.Output.ReadAsync(buf, cts.Token); }
                catch (IOException) { break; } // le shell s'est terminé : le côté maître du terminal renvoie EIO
                if (n == 0) break;
                await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, true, cts.Token);
            }
        }, cts.Token);

        try { await Task.WhenAny(fromBrowser, toBrowser); }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException) { }
        session.Dispose(); // termine le shell, ce qui débloque la lecture en cours
        await cts.CancelAsync();
        try { await Task.WhenAll(fromBrowser, toBrowser); }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException) { }
        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch (WebSocketException) { }
        return Results.Empty;
    }

    public static bool TryParseResize(byte[] json, out int cols, out int rows)
    {
        cols = rows = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("type").GetString() != "resize") return false;
            cols = root.GetProperty("cols").GetInt32();
            rows = root.GetProperty("rows").GetInt32();
            return cols > 0 && rows > 0;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return false; }
    }
}
