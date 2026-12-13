using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Nas.Web.Auth;
using Nas.Web.Data;

namespace Nas.Web.Api;

/// <summary>
/// The tokens of the devices signed in through the API. A token is 256 random bits; only its hash is kept. Like a web session it
/// stops working when the account loses the administrator role or changes its password.
/// </summary>
public sealed class ApiTokens(Db db, AdminAccounts accounts)
{
    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>A new token for this account on this device; the one the device had before is forgotten.</summary>
    public async Task<string> IssueAsync(SignIn account, string device)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        using var c = db.Open();
        await c.ExecuteAsync("""
            DELETE FROM ApiTokens WHERE User = @user AND Device = @device;
            INSERT INTO ApiTokens(Hash, User, Stamp, Device, CreatedUtc) VALUES(@hash, @user, @stamp, @device, @now)
            """, new { user = account.Name, device, hash = Hash(token), stamp = account.Stamp, now = DateTime.UtcNow });
        return token;
    }

    public async Task<ClaimsPrincipal?> AuthenticateAsync(string token)
    {
        using var c = db.Open();
        var row = await c.QuerySingleOrDefaultAsync<(string User, string Stamp)>("SELECT User, Stamp FROM ApiTokens WHERE Hash = @hash", new { hash = Hash(token) });
        if (row.User is null) return null;
        var user = AdminAccounts.PrincipalFor(new SignIn(row.User, row.Stamp));
        if (await accounts.IsStillValidAsync(user)) return user;
        await RevokeAsync(token);
        return null;
    }

    public async Task RevokeAsync(string token)
    {
        using var c = db.Open();
        await c.ExecuteAsync("DELETE FROM ApiTokens WHERE Hash = @hash", new { hash = Hash(token) });
    }
}

/// <summary>Reads “Authorization: Bearer …”. The API accepts nothing else: a browser cookie cannot be used to call it.</summary>
public sealed class ApiTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiTokens tokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiToken";

    public static string? TokenOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (TokenOf(Request) is not { Length: > 0 } token) return AuthenticateResult.NoResult();
        return await tokens.AuthenticateAsync(token) is { } user
            ? AuthenticateResult.Success(new AuthenticationTicket(user, SchemeName))
            : AuthenticateResult.Fail("Unknown token.");
    }
}
