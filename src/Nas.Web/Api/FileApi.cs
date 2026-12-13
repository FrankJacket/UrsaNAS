using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Nas.Contracts;
using Nas.Web.Auth;
using Nas.Web.Data;
using Nas.Web.Localization;

namespace Nas.Web.Api;

/// <summary>
/// The API of the File Manager (/api/v1). Every change goes through the same services as the pages (rules, permissions, shares,
/// audit log); nothing calls the agent to write.
/// </summary>
public static class FileApi
{
    public const int Version = 1;
    const int MaxDeviceLength = 60;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1").AddEndpointFilter(Errors);
        api.MapGet("/info", (IConfiguration cfg) => new ApiInfo("UrsaNAS", ProductVersion(cfg), Version)).AllowAnonymous();
        api.MapPost("/session", SignInAsync).AllowAnonymous();

        var signedIn = api.MapGroup("")
            .RequireAuthorization(new AuthorizationPolicyBuilder(ApiTokenHandler.SchemeName).RequireAuthenticatedUser().Build())
            .AddEndpointFilter(AsUser);
        signedIn.MapDelete("/session", SignOutAsync);
        signedIn.MapGet("/locations", LocationsAsync);
        signedIn.MapGet("/items", ItemsAsync);
        signedIn.MapDelete("/items", async (string location, string path, bool? file, NasOperations ops, AgentClient agent) =>
        {
            await CheckLocationsAsync(agent, location);
            await ops.DeleteFolderAsync(location, path, file == true);
            return Results.NoContent();
        });
        signedIn.MapPost("/folders", async (ApiFolderRequest r, NasOperations ops, AgentClient agent) =>
        {
            await CheckLocationsAsync(agent, r.Location);
            await ops.CreateFolderAsync(r.Location, r.Path, r.Name);
            return Results.NoContent();
        });
        signedIn.MapPost("/items/rename", async (ApiRenameRequest r, NasOperations ops, AgentClient agent) =>
        {
            await CheckLocationsAsync(agent, r.Location);
            await ops.MoveFolderAsync(r.Location, r.Path, NasOperations.ParentOf(r.Path), r.Name, r.IsFile);
            return Results.NoContent();
        });
        signedIn.MapPost("/jobs", TransferAsync);
        signedIn.MapGet("/jobs", JobsAsync);
        signedIn.MapGet("/jobs/{id:long}", async (long id, FileJobRepo jobs, FileJobCoordinator coordinator, AgentClient agent) =>
            (await JobsAsync(jobs, coordinator, agent)).FirstOrDefault(j => j.Id == id) is { } job ? Results.Ok(job) : Results.NotFound());
        signedIn.MapDelete("/jobs/{id:long}", async (long id, FileJobRepo jobs, FileJobCoordinator coordinator) =>
        {
            if ((await jobs.GetAsync()).FirstOrDefault(j => j.Id == id) is not { } job) return Results.NotFound();
            if (job.Status is null) await coordinator.CancelAsync(id); else await coordinator.DismissAsync(id);
            return Results.NoContent();
        });
    }

    static string Language => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    static string Translate(string? message) => Translator.Translate(message, Language);

    static IResult Error(string message, int status) => Results.Json(new ApiError(Translate(message)), statusCode: status);

    /// <summary>The refusals of the services are answered in the language of the caller (Accept-Language).</summary>
    static async ValueTask<object?> Errors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (AgentException e) { return Error(e.Message, StatusCodes.Status400BadRequest); }
        catch (HttpRequestException) { return Error("Agent unreachable.", StatusCodes.Status503ServiceUnavailable); }
    }

    /// <summary>The services name the signed-in user in the audit log from the authentication state of the pages: give them this one.</summary>
    static ValueTask<object?> AsUser(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var state = context.HttpContext.RequestServices.GetRequiredService<AuthenticationStateProvider>();
        ((IHostEnvironmentAuthenticationStateProvider)state).SetAuthenticationState(Task.FromResult(new AuthenticationState(context.HttpContext.User)));
        return next(context);
    }

    static string ProductVersion(IConfiguration cfg)
    {
        var file = cfg["Update:VersionFile"] ?? "/opt/ursanas/VERSION";
        try { return File.ReadAllText(file).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "0.0.0-dev"; } // a development run has no such file
    }

    // ---- Session

    static async Task<IResult> SignInAsync(ApiSignInRequest r, HttpContext ctx, AdminAccounts accounts, LoginThrottle throttle, ApiTokens tokens, Repo repo)
    {
        static string Trunc(string s) => s.Length > 40 ? s[..40] : s;
        var name = r.Name ?? "";
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        if (throttle.IsLocked(name, ip)) return Error("Too many failed attempts. Try again in a few minutes.", StatusCodes.Status429TooManyRequests);

        var account = await accounts.ValidateAsync(name, r.Password, ctx.RequestAborted);
        if (!account.Ok)
        {
            throttle.Fail(name, ip);
            await repo.AuditAsync("unknown", "Sign-in refused", Msg.F("{0} from {1}", Trunc(name), ip));
            return account.NotAdmin
                ? Error("This account is not an administrator.", StatusCodes.Status403Forbidden)
                : Error("Incorrect username or password.", StatusCodes.Status401Unauthorized);
        }
        throttle.Success(name);
        var device = (r.Device ?? "").Trim();
        if (device.Length > MaxDeviceLength) device = device[..MaxDeviceLength];
        var token = await tokens.IssueAsync(account, device);
        await repo.AuditAsync(account.Name!, "Sign-in", Msg.F("{0} from {1}", device.Length > 0 ? device : "API", ip));
        return Results.Ok(new ApiSignInResponse(token, account.Name!));
    }

    static async Task<IResult> SignOutAsync(HttpContext ctx, ApiTokens tokens)
    {
        await tokens.RevokeAsync(ApiTokenHandler.TokenOf(ctx.Request)!);
        return Results.NoContent();
    }

    // ---- Browsing

    static async Task<List<ApiLocation>> LocationsAsync(AgentClient agent)
    {
        var list = (await agent.GetVolumesAsync())
            .Select(v => new ApiLocation(v.MountPoint, ShareEditor.VolumeLabel(v), v.Kind, v.FileSystem, v.TotalBytes, v.FreeBytes)).ToList();
        list.AddRange((await agent.GetRemotesAsync()).Where(r => r.Mounted)
            .Select(r => new ApiLocation(r.MountPoint, r.Name, "remote", r.Type, r.TotalBytes, r.FreeBytes)));
        return list.OrderBy(l => l.Kind == "remote").ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Only the places listed by “/locations” can be named: not any folder of the system.</summary>
    static async Task CheckLocationsAsync(AgentClient agent, params string[] locations)
    {
        var known = (await LocationsAsync(agent)).Select(l => l.Location).ToHashSet(StringComparer.Ordinal);
        if (locations.Any(l => l is null || !known.Contains(l))) throw new AgentException(Msg.F("Unknown location."));
    }

    static async Task<List<ApiItem>> ItemsAsync(string location, string? path, AgentClient agent, Repo repo)
    {
        await CheckLocationsAsync(agent, location);
        path ??= "";
        if (AclRules.ValidateFolderPath(path) is { } e) throw new AgentException(e);
        var listing = await agent.GetFoldersAsync(location, path, files: true);
        var volumes = await agent.GetVolumesAsync();
        var shared = (await repo.GetSharesAsync()).Select(s => (s.Name, Path: ShareEditor.PathOf(volumes, s))).Where(s => s.Path is not null)
            .GroupBy(s => s.Path!).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
        var folder = path.Length == 0 ? location : location.TrimEnd('/') + "/" + path;
        return listing.Folders.Select(f => new ApiItem(f.Name, false, 0, f.ModifiedUtc, shared.GetValueOrDefault(folder.TrimEnd('/') + "/" + f.Name)))
            .Concat((listing.Files ?? []).Select(f => new ApiItem(f.Name, true, f.Size, f.ModifiedUtc))).ToList();
    }

    // ---- Copies and moves

    static async Task<IResult> TransferAsync(ApiTransferRequest r, NasOperations ops, FileJobCoordinator coordinator, AgentClient agent)
    {
        await CheckLocationsAsync(agent, r.Location, r.DestLocation);
        if (r.Items is not { Count: > 0 }) throw new AgentException(Msg.F("Nothing is selected."));
        var dest = r.DestPath ?? "";
        var actor = await ops.ActorAsync();
        var results = new List<ApiTransferResult>();
        foreach (var item in r.Items) // one refusal does not stop the others
        {
            try
            {
                var path = item.Path ?? "";
                var parent = NasOperations.ParentOf(path);
                var name = path[(path.LastIndexOf('/') + 1)..];
                var sameLocation = r.Location == r.DestLocation;
                if (sameLocation && dest == parent)
                {
                    if (r.Move) { results.Add(new(path, true)); continue; } // already there
                    name = CopyName(name, item.IsFile); // a copy next to the original needs another name
                }
                if (sameLocation && r.Move) // a move inside the location is a rename: immediate
                {
                    await ops.MoveFolderAsync(r.Location, path, dest, name, item.IsFile);
                    results.Add(new(path, true));
                    continue;
                }
                var job = new FileJobRow { Move = r.Move, Location = r.Location, Path = path, DestLocation = r.DestLocation, DestParent = dest, NewName = name, IsFile = item.IsFile, Actor = actor };
                await coordinator.StartAsync(job);
                results.Add(new(path, true, job.Id));
            }
            catch (AgentException e) { results.Add(new(item.Path ?? "", false, Error: Translate(e.Message))); }
        }
        return Results.Ok(results);
    }

    static string CopyName(string name, bool isFile)
    {
        var dot = isFile ? name.LastIndexOf('.') : -1;
        var template = Translate("{0} - copy");
        return dot > 0 ? string.Format(template, name[..dot]) + name[dot..] : string.Format(template, name);
    }

    static async Task<List<ApiJob>> JobsAsync(FileJobRepo jobs, FileJobCoordinator coordinator, AgentClient agent)
    {
        var live = (await agent.GetFileJobsAsync()).ToDictionary(s => s.Id);
        if (live.Values.Any(s => s.Finished)) await coordinator.SyncAsync(); // without waiting for the monitor
        return (await jobs.GetAsync()).Select(j =>
        {
            var s = j.Status is null ? live.GetValueOrDefault(j.Id) : null;
            var state = j.Status ?? (s is null ? nameof(FileJobState.Queued) : s.Finished ? nameof(FileJobState.Finishing) : s.State.ToString());
            return new ApiJob(j.Id, j.Move, j.Location, j.Path, j.DestLocation, j.DestParent.Length == 0 ? j.NewName : j.DestParent + "/" + j.NewName,
                state, j.Message is null ? null : Translate(j.Message), s?.BytesDone ?? 0, s?.BytesTotal ?? 0, s?.FilesDone ?? 0, s?.FilesTotal ?? 0, s?.Current);
        }).ToList();
    }
}
