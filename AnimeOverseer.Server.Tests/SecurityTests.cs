using Microsoft.AspNetCore.DataProtection;
using Xunit;
using System.Net;
using System.Security.Claims;
using AnimeOverseer.Server.Services;
using AnimeOverseer.Server.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace AnimeOverseer.Server.Tests;

public class IntegrationUrlTests
{
    [Theory]
    [InlineData("sonarr:8989", "http://sonarr:8989")]
    [InlineData(" http://192.168.1.10:8989/ ", "http://192.168.1.10:8989")]
    [InlineData("https://media.example/sonarr/", "https://media.example/sonarr")]
    public void AcceptsPlainBaseUrls(string input, string expected)
    {
        Assert.True(IntegrationUrl.TryNormalize(input, out var url, out _));
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data?")]
    [InlineData("http://internal/admin#")]
    [InlineData("http://user:pass@sonarr:8989")]
    [InlineData("ftp://sonarr")]
    [InlineData("file:///etc/passwd")]
    [InlineData("")]
    public void RejectsUrlsThatCouldRedirectTheFixedApiPath(string input)
        => Assert.False(IntegrationUrl.TryNormalize(input, out _, out _));
}

public class StoredSecretTests
{
    [Fact]
    public void TypedKeyWins()
    {
        Assert.True(StoredSecret.TryResolve(" new ", "old", "http://elsewhere", "http://sonarr:8989", out var key, out _));
        Assert.Equal("new", key);
    }

    [Fact]
    public void SavedKeyIsReusedForTheSavedUrl()
    {
        Assert.True(StoredSecret.TryResolve("", "old", "sonarr:8989/", "http://sonarr:8989", out var key, out _));
        Assert.Equal("old", key);
    }

    [Fact]
    public void SavedKeyIsNotSentToADifferentUrl()
    {
        Assert.False(StoredSecret.TryResolve("", "old", "http://attacker.example", "http://sonarr:8989", out var key, out var error));
        Assert.Equal("", key);
        Assert.Contains("Re-enter", error);
    }
}

public class NetworkAccessTests
{
    private static HeaderDictionary NoHeaders() => new();

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.20")]
    [InlineData("10.4.5.6")]
    [InlineData("172.20.0.1")]
    [InlineData("::1")]
    [InlineData("fd12::1")]
    [InlineData("::ffff:192.168.0.5")]
    public void PrivateAddressesAreLocal(string address)
        => Assert.True(NetworkAccess.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("2001:4860::1")]
    public void PublicAddressesAreNotLocal(string address)
        => Assert.False(NetworkAccess.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public void BypassNeedsTheOptionTurnedOn()
    {
        var local = IPAddress.Parse("192.168.1.20");
        Assert.False(NetworkAccess.IsTrusted(local, NoHeaders(), trustPrivateNetworks: false, []));
        Assert.True(NetworkAccess.IsTrusted(local, NoHeaders(), trustPrivateNetworks: true, []));
    }

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("Forwarded")]
    [InlineData("X-Real-IP")]
    public void ProxiedRequestsAreNeverTrusted(string header)
    {
        var headers = new HeaderDictionary { [header] = "203.0.113.9" };
        Assert.False(NetworkAccess.IsTrusted(IPAddress.Loopback, headers, trustPrivateNetworks: true, []));
        Assert.False(NetworkAccess.IsDirectPrivateRequest(IPAddress.Loopback, headers));
    }

    [Fact]
    public void ExtraNetworksAreTrustedOnTheirOwn()
    {
        Assert.True(NetworkAccess.TryParseNetworks("100.64.0.0/10\n203.0.113.7", out var networks, out _));
        Assert.True(NetworkAccess.IsTrusted(IPAddress.Parse("100.101.1.2"), NoHeaders(), trustPrivateNetworks: false, networks));
        Assert.True(NetworkAccess.IsTrusted(IPAddress.Parse("203.0.113.7"), NoHeaders(), trustPrivateNetworks: false, networks));
        Assert.False(NetworkAccess.IsTrusted(IPAddress.Parse("203.0.113.8"), NoHeaders(), trustPrivateNetworks: false, networks));
    }

    [Fact]
    public void RejectsMalformedNetworks()
    {
        Assert.False(NetworkAccess.TryParseNetworks("192.168.1.0/24\nnot-a-network", out var networks, out var error));
        Assert.Empty(networks);
        Assert.Contains("not-a-network", error);
    }
}

public class ReturnUrlTests
{
    [Theory]
    [InlineData("/settings?tab=servers", "/settings?tab=servers")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData(null, "/")]
    public void OnlyLocalPathsAreAllowed(string? input, string expected)
        => Assert.Equal(expected, AuthEndpoints.SafeReturnUrl(input));
}

public class AuthServiceTests : SqliteIntegrationTestBase
{
    private AuthService CreateAuth(Dictionary<string, string?>? config = null)
        => new(new SettingsService(CreateDb(), new MemoryCache(new MemoryCacheOptions()), new EphemeralDataProtectionProvider()),
            new ConfigurationBuilder().AddInMemoryCollection(config ?? []).Build());

    [Fact]
    public async Task CreatesAccountAndSignsIn()
    {
        var auth = CreateAuth();
        Assert.False(await auth.HasAccountAsync());
        Assert.Null(await auth.CreateAccountAsync("admin", "correct horse", "correct horse"));
        Assert.True(await auth.HasAccountAsync());

        var principal = await auth.SignInAsync("Admin", "correct horse");
        Assert.NotNull(principal);
        Assert.Equal("admin", principal!.Identity!.Name);
        Assert.True(await auth.IsSessionCurrentAsync(principal));

        Assert.Null(await auth.SignInAsync("admin", "wrong password"));
        Assert.Null(await auth.SignInAsync("someone", "correct horse"));
    }

    [Fact]
    public async Task OnlyOneAccountCanBeCreated()
    {
        var auth = CreateAuth();
        Assert.Null(await auth.CreateAccountAsync("admin", "password1", "password1"));
        Assert.NotNull(await auth.CreateAccountAsync("intruder", "password2", "password2"));
        Assert.Null(await auth.SignInAsync("intruder", "password2"));
    }

    [Theory]
    [InlineData("", "password1", "password1")]
    [InlineData("admin", "short", "short")]
    [InlineData("admin", "password1", "password2")]
    public async Task RejectsWeakOrMismatchedCredentials(string user, string password, string confirm)
    {
        var auth = CreateAuth();
        var error = await auth.CreateAccountAsync(user, password, confirm);
        Assert.Contains(error, AuthService.CredentialMessages);
        Assert.False(await auth.HasAccountAsync());
    }

    [Fact]
    public async Task ChangingThePasswordEndsExistingSessions()
    {
        var auth = CreateAuth();
        await auth.CreateAccountAsync("admin", "password1", "password1");
        var oldSession = (await auth.SignInAsync("admin", "password1"))!;

        Assert.NotNull(await auth.ChangePasswordAsync("wrong", "password2", "password2"));
        Assert.Null(await auth.ChangePasswordAsync("password1", "password2", "password2"));

        Assert.False(await auth.IsSessionCurrentAsync(oldSession));
        Assert.Null(await auth.SignInAsync("admin", "password1"));
        Assert.NotNull(await auth.SignInAsync("admin", "password2"));
    }

    [Fact]
    public async Task ForgedSessionIsRejected()
    {
        var auth = CreateAuth();
        await auth.CreateAccountAsync("admin", "password1", "password1");
        var forged = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim(AuthService.StampClaim, "guess")], "Cookies"));
        Assert.False(await auth.IsSessionCurrentAsync(forged));
    }

    [Fact]
    public async Task SeedsAccountFromConfiguration()
    {
        var auth = CreateAuth(new() { ["Auth:Username"] = "owner", ["Auth:Password"] = "from-env-var" });
        await auth.SeedFromConfigurationAsync();
        Assert.NotNull(await auth.SignInAsync("owner", "from-env-var"));
    }

    private static readonly Dictionary<string, string?> ResetConfig = new() { ["Auth:Reset"] = "true" };

    [Fact]
    public async Task ResetDeletesAccountEndsSessionsAndKeepsAccessOptions()
    {
        var auth = CreateAuth();
        await auth.CreateAccountAsync("admin", "password1", "password1");
        await auth.SaveAccessOptionsAsync(true, "100.64.0.0/10");
        var oldSession = (await auth.SignInAsync("admin", "password1"))!;

        var reset = CreateAuth(ResetConfig);
        Assert.Equal(AccountResetResult.Reset, await reset.ApplyConfiguredResetAsync());

        Assert.False(await reset.HasAccountAsync());
        Assert.False(await reset.IsSessionCurrentAsync(oldSession));
        Assert.Null(await reset.SignInAsync("admin", "password1"));
        Assert.True((await reset.GetAccessOptionsAsync()).BypassLocalNetwork);

        Assert.Null(await reset.CreateAccountAsync("newowner", "password2", "password2"));
        Assert.False(await reset.IsSessionCurrentAsync(oldSession));
    }

    [Fact]
    public async Task ResetLeftSetDoesNotWipeTheNewAccountOnLaterStarts()
    {
        Assert.Equal(AccountResetResult.Reset, await CreateAuth(ResetConfig).ApplyConfiguredResetAsync());
        await CreateAuth().CreateAccountAsync("admin", "password1", "password1");

        var restarted = CreateAuth(ResetConfig);
        Assert.Equal(AccountResetResult.AlreadyApplied, await restarted.ApplyConfiguredResetAsync());
        Assert.NotNull(await restarted.SignInAsync("admin", "password1"));
    }

    [Fact]
    public async Task StartingWithoutResetRearmsIt()
    {
        await CreateAuth(ResetConfig).ApplyConfiguredResetAsync();
        await CreateAuth().CreateAccountAsync("admin", "password1", "password1");

        Assert.Equal(AccountResetResult.NotRequested, await CreateAuth().ApplyConfiguredResetAsync());
        Assert.Equal(AccountResetResult.Reset, await CreateAuth(ResetConfig).ApplyConfiguredResetAsync());
        Assert.False(await CreateAuth().HasAccountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("yes")]
    public async Task ResetOnlyRunsWhenExplicitlyTrue(string? value)
    {
        var auth = CreateAuth();
        await auth.CreateAccountAsync("admin", "password1", "password1");
        Assert.Equal(AccountResetResult.NotRequested, await CreateAuth(new() { ["Auth:Reset"] = value }).ApplyConfiguredResetAsync());
        Assert.True(await CreateAuth().HasAccountAsync());
    }

    [Fact]
    public async Task ResetWithCredentialsReplacesTheAccount()
    {
        await CreateAuth().CreateAccountAsync("admin", "password1", "password1");

        var auth = CreateAuth(new() { ["Auth:Reset"] = "true", ["Auth:Username"] = "owner", ["Auth:Password"] = "from-env-var" });
        await auth.ApplyConfiguredResetAsync();
        await auth.SeedFromConfigurationAsync();

        Assert.Null(await auth.SignInAsync("admin", "password1"));
        Assert.NotNull(await auth.SignInAsync("owner", "from-env-var"));
    }

    [Fact]
    public async Task SavesAndAppliesAccessOptions()
    {
        var auth = CreateAuth();
        Assert.NotNull(await auth.SaveAccessOptionsAsync(true, "garbage"));
        Assert.Null(await auth.SaveAccessOptionsAsync(true, "100.64.0.0/10"));

        var options = await auth.GetAccessOptionsAsync();
        Assert.True(options.BypassLocalNetwork);
        Assert.Equal("100.64.0.0/10", options.TrustedNetworks);
        Assert.True(await auth.IsTrustedAsync(IPAddress.Parse("192.168.1.5"), new HeaderDictionary()));
        Assert.False(await auth.IsTrustedAsync(IPAddress.Parse("8.8.8.8"), new HeaderDictionary()));
    }
}

public class AccessGateTests : SqliteIntegrationTestBase
{
    private async Task<(AuthService Auth, Func<HttpContext, Task<bool>> Run)> CreateGateAsync(bool withAccount, bool bypass = false)
    {
        var auth = new AuthService(new SettingsService(CreateDb(), new MemoryCache(new MemoryCacheOptions()), new EphemeralDataProtectionProvider()), new ConfigurationBuilder().Build());
        if (withAccount) await auth.CreateAccountAsync("admin", "password1", "password1");
        await auth.SaveAccessOptionsAsync(bypass, null);

        return (auth, async context =>
        {
            var reached = false;
            await new AccessGateMiddleware(_ => { reached = true; return Task.CompletedTask; }).InvokeAsync(context, auth);
            return reached;
        });
    }

    private static DefaultHttpContext Request(string path, string ip = "203.0.113.5", string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        return context;
    }

    [Fact]
    public async Task WithoutAnAccountEverythingGoesToSetup()
    {
        var (_, run) = await CreateGateAsync(withAccount: false);
        var context = Request("/settings", ip: "192.168.1.5");
        Assert.False(await run(context));
        Assert.Equal("/setup", context.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task AnonymousPageRequestIsSentToSignIn()
    {
        var (_, run) = await CreateGateAsync(withAccount: true);
        var context = Request("/settings");
        context.Request.QueryString = new QueryString("?tab=servers");
        Assert.False(await run(context));
        Assert.Equal("/login?returnUrl=%2Fsettings%3Ftab%3Dservers", context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("/api/anime/1", "GET")]
    [InlineData("/_blazor/negotiate", "POST")]
    [InlineData("/api/request", "POST")]
    public async Task AnonymousApiAndCircuitRequestsGet401(string path, string method)
    {
        var (_, run) = await CreateGateAsync(withAccount: true);
        var context = Request(path, method: method);
        Assert.False(await run(context));
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task SignInPagesStayOpen()
    {
        var (_, run) = await CreateGateAsync(withAccount: true);
        Assert.True(await run(Request("/login")));
        Assert.True(await run(Request("/auth/login", method: "POST")));
    }

    [Fact]
    public async Task SignedInUserIsAllowed()
    {
        var (auth, run) = await CreateGateAsync(withAccount: true);
        var context = Request("/settings");
        context.User = (await auth.SignInAsync("admin", "password1"))!;
        Assert.True(await run(context));
    }

    [Fact]
    public async Task LocalBypassOnlyAppliesWhenEnabledAndNotProxied()
    {
        var (_, runOff) = await CreateGateAsync(withAccount: true, bypass: false);
        Assert.False(await runOff(Request("/settings", ip: "192.168.1.5")));

        var (_, runOn) = await CreateGateAsync(withAccount: true, bypass: true);
        Assert.True(await runOn(Request("/settings", ip: "192.168.1.5")));
        Assert.False(await runOn(Request("/settings", ip: "8.8.8.8")));

        var proxied = Request("/settings", ip: "127.0.0.1");
        proxied.Request.Headers["X-Forwarded-For"] = "8.8.8.8";
        Assert.False(await runOn(proxied));
    }
}
