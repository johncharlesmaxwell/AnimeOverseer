using AnimeOverseer.Server.Models;
using AnimeOverseer.Server.Services;
using AnimeOverseer.Server.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AnimeOverseer.Server.Tests;

public class SecretSettingsTests : SqliteIntegrationTestBase
{
    private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();

    private SettingsService CreateSettings(IDataProtectionProvider? keys = null)
        => new(CreateDb(), new MemoryCache(new MemoryCacheOptions()), keys ?? _keys);

    private async Task<string?> RawValueAsync(string key)
    {
        await using var db = CreateDb();
        return await db.AppSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    [Theory]
    [InlineData("sonarr.apikey")]
    [InlineData("radarr.apikey")]
    [InlineData("plex.token")]
    [InlineData("jellyfin.apikey")]
    [InlineData("animeschedule.applicationToken")]
    [InlineData("myanimelist.clientSecret")]
    [InlineData("myanimelist.accessToken")]
    [InlineData("animeschedule.refreshToken")]
    [InlineData("oauth.myanimelist.pending")]
    public async Task Secrets_are_encrypted_in_the_database_and_read_back(string key)
    {
        await CreateSettings().SetAsync(key, "super-secret-value");

        var raw = await RawValueAsync(key);
        Assert.StartsWith(SecretSettings.Prefix, raw);
        Assert.DoesNotContain("super-secret-value", raw);
        Assert.Equal("super-secret-value", await CreateSettings().GetAsync(key));
    }

    [Theory]
    [InlineData("sonarr.url")]
    [InlineData("myanimelist.clientId")]
    [InlineData("myanimelist.tokenExpiresAt")]
    [InlineData("auth.passwordHash")]
    public async Task Ordinary_settings_stay_plain_text(string key)
    {
        await CreateSettings().SetAsync(key, "value");
        Assert.Equal("value", await RawValueAsync(key));
    }

    [Fact]
    public async Task Cleared_secrets_stay_empty()
    {
        var settings = CreateSettings();
        await settings.SetAsync("sonarr.apikey", "");
        await settings.SetAsync("radarr.apikey", null);

        Assert.Equal("", await RawValueAsync("sonarr.apikey"));
        Assert.Null(await RawValueAsync("radarr.apikey"));
    }

    [Fact]
    public async Task Plain_text_secrets_from_older_versions_are_encrypted_at_startup()
    {
        await using (var db = CreateDb())
        {
            db.AppSettings.AddRange(
                new AppSetting { Key = "sonarr.apikey", Value = "legacy-key" },
                new AppSetting { Key = "plex.token", Value = "" },
                new AppSetting { Key = "sonarr.url", Value = "http://sonarr:8989" });
            await db.SaveChangesAsync();
        }

        // Readable before the upgrade runs, so nothing breaks in between.
        Assert.Equal("legacy-key", await CreateSettings().GetAsync("sonarr.apikey"));

        var (encrypted, unreadable) = await CreateSettings().EncryptStoredSecretsAsync();

        Assert.Equal((1, 0), (encrypted, unreadable));
        Assert.StartsWith(SecretSettings.Prefix, await RawValueAsync("sonarr.apikey"));
        Assert.Equal("", await RawValueAsync("plex.token"));
        Assert.Equal("http://sonarr:8989", await RawValueAsync("sonarr.url"));
        Assert.Equal("legacy-key", await CreateSettings().GetAsync("sonarr.apikey"));
        Assert.Equal((0, 0), await CreateSettings().EncryptStoredSecretsAsync());
    }

    [Fact]
    public async Task Secrets_from_a_lost_key_ring_read_as_not_set()
    {
        await CreateSettings().SetAsync("jellyfin.apikey", "old");

        var otherKeys = new EphemeralDataProtectionProvider();
        Assert.Null(await CreateSettings(otherKeys).GetAsync("jellyfin.apikey"));
        Assert.Equal((0, 1), await CreateSettings(otherKeys).EncryptStoredSecretsAsync());
    }
}

public class ForwardedHttpsTests
{
    [Theory]
    [InlineData("X-Forwarded-Proto", "https", true)]
    [InlineData("X-Forwarded-Proto", "HTTPS", true)]
    [InlineData("X-Forwarded-Proto", "https, http", true)]
    [InlineData("X-Forwarded-Proto", "http", false)]
    [InlineData("Forwarded", "for=192.0.2.1;proto=https", true)]
    [InlineData("Forwarded", "for=192.0.2.1;proto=\"https\";host=a.example", true)]
    [InlineData("Forwarded", "for=192.0.2.1;proto=http, proto=https", false)]
    [InlineData("X-Forwarded-For", "192.0.2.1", false)]
    public void Detects_https_at_the_proxy(string header, string value, bool expected)
    {
        var headers = new HeaderDictionary { [header] = value };
        Assert.Equal(expected, NetworkAccess.ForwardedOverHttps(headers));
    }
}
