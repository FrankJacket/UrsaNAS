using Microsoft.Extensions.Configuration;
using Nas.Contracts;
using Nas.Web;
using Nas.Web.Api;
using Nas.Web.Auth;
using Nas.Web.Data;

namespace Nas.Agent.Tests;

public class ApiTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-api-" + Guid.NewGuid().ToString("N"));
    readonly FakeDirectory _users = new();
    readonly ApiTokens _tokens;

    public ApiTests()
    {
        var db = new Db(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataDir"] = _dir }).Build());
        db.Init();
        _tokens = new ApiTokens(db, new AdminAccounts(new Repo(db), _users));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // Each test uses its own account: the accounts keep what the agent answered for a few seconds.
    Task<string> IssueAsync(string user, string device = "phone")
    {
        _users.Accounts.TryAdd(user, ("secret-1", true, 1));
        return _tokens.IssueAsync(new SignIn(user, user + "#1"), device);
    }

    [Fact]
    public async Task A_token_identifies_its_user_until_it_is_revoked()
    {
        var token = await IssueAsync("api-ana");
        Assert.Equal("api-ana", (await _tokens.AuthenticateAsync(token))!.Identity!.Name);
        Assert.Null(await _tokens.AuthenticateAsync(token + "x"));

        await _tokens.RevokeAsync(token);
        Assert.Null(await _tokens.AuthenticateAsync(token));
    }

    [Theory]
    [InlineData("api-bob", true, 2)] // the password changed
    [InlineData("api-eve", false, 1)] // no longer an administrator
    public async Task A_token_stops_with_the_rights_of_the_account(string user, bool admin, int version)
    {
        var token = await IssueAsync(user);
        _users.Accounts[user] = ("secret-2", admin, version);
        Assert.Null(await _tokens.AuthenticateAsync(token));
    }

    [Fact]
    public async Task Signing_in_again_on_a_device_replaces_its_token()
    {
        var first = await IssueAsync("api-max");
        var other = await IssueAsync("api-max", "tablet");
        var second = await IssueAsync("api-max");
        Assert.Null(await _tokens.AuthenticateAsync(first));
        Assert.NotNull(await _tokens.AuthenticateAsync(other));
        Assert.NotNull(await _tokens.AuthenticateAsync(second));
    }

    [Fact]
    public async Task The_API_is_off_unless_the_setting_says_so()
    {
        var db = new Db(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataDir"] = _dir }).Build());
        var repo = new Repo(db);
        Assert.False(ApiHost.IsEnabled(Path.Combine(_dir, "missing.db")));
        Assert.False(ApiHost.IsEnabled(db.DbFile));
        Assert.False(await repo.GetApiEnabledAsync());
        await repo.SetApiEnabledAsync(true);
        Assert.True(ApiHost.IsEnabled(db.DbFile));
        Assert.True(await repo.GetApiEnabledAsync());
        await repo.SetApiEnabledAsync(false);
        Assert.False(ApiHost.IsEnabled(db.DbFile));
    }

    [Theory]
    [InlineData(32080, "/api/v1/info", true)]
    [InlineData(32080, "/", false)]
    [InlineData(32080, "/login", false)]
    [InlineData(8080, "/api/v1/info", false)]
    [InlineData(8080, "/API/v1/info", false)]
    [InlineData(8080, "/login", true)]
    public void The_API_and_the_interface_each_have_their_port(int localPort, string path, bool allowed) =>
        Assert.Equal(allowed, ApiHost.Allowed(localPort, 32080, path));
}
