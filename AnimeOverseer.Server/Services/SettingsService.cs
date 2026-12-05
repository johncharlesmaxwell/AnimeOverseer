using System.Security.Cryptography;
using AnimeOverseer.Server.Data;
using AnimeOverseer.Server.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AnimeOverseer.Server.Services;

public class SettingsService(AnimeDbContext db, IMemoryCache memoryCache, IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector(SecretSettings.Purpose);

    public async Task<string?> GetAsync(string key)
    {
        var cacheKey = $"settings:{key}";
        if (memoryCache.TryGetValue(cacheKey, out string? cached)) return cached;

        var stored = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key))?.Value;
        var value = SecretSettings.IsSecret(key) ? Reveal(stored) : stored;
        memoryCache.Set(cacheKey, value, TimeSpan.FromMinutes(10));
        return value;
    }

    public async Task SetAsync(string key, string? value)
    {
        var stored = SecretSettings.IsSecret(key) ? Conceal(value) : value;
        var existing = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == key);
        if (existing != null)
            existing.Value = stored;
        else
            db.AppSettings.Add(new AppSetting { Key = key, Value = stored });
        await db.SaveChangesAsync();
        memoryCache.Remove($"settings:{key}");
    }

    /// <summary>
    /// Encrypts secrets saved by versions that stored them as plain text. Returns how many were encrypted
    /// and how many encrypted secrets can no longer be read (their Data Protection key is gone).
    /// </summary>
    public async Task<(int Encrypted, int Unreadable)> EncryptStoredSecretsAsync()
    {
        var encrypted = 0;
        var unreadable = 0;
        foreach (var setting in await db.AppSettings.ToListAsync())
        {
            if (!SecretSettings.IsSecret(setting.Key) || string.IsNullOrEmpty(setting.Value)) continue;
            if (setting.Value.StartsWith(SecretSettings.Prefix, StringComparison.Ordinal))
            {
                if (Reveal(setting.Value) is null) unreadable++;
                continue;
            }
            setting.Value = Conceal(setting.Value);
            memoryCache.Remove($"settings:{setting.Key}");
            encrypted++;
        }
        if (encrypted > 0) await db.SaveChangesAsync();
        return (encrypted, unreadable);
    }

    // Empty strings stay empty so "cleared" and "never set" read the same as before.
    private string? Conceal(string? value)
        => string.IsNullOrEmpty(value) ? value : SecretSettings.Prefix + _protector.Protect(value);

    private string? Reveal(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(SecretSettings.Prefix, StringComparison.Ordinal))
            return stored; // plain text from an older version, encrypted at the next start
        try
        {
            return _protector.Unprotect(stored[SecretSettings.Prefix.Length..]);
        }
        catch (CryptographicException)
        {
            return null; // the key ring was lost or replaced; the secret reads as "not set" and must be entered again
        }
    }
}

/// <summary>
/// Settings that hold credentials. They are encrypted with the app's Data Protection keys (AES-256-CBC with
/// HMAC-SHA256) before they reach the database, so a copy of the database alone does not reveal them.
/// </summary>
public static class SecretSettings
{
    public const string Purpose = "AnimeOverseer.Settings.Secrets.v1";
    public const string Prefix = "enc:v1:";

    private static readonly HashSet<string> Exact = new(StringComparer.OrdinalIgnoreCase)
    {
        "sonarr.apikey", "radarr.apikey", "plex.token", "jellyfin.apikey", "animeschedule.applicationToken",
    };

    private static readonly string[] Suffixes = [".clientSecret", ".accessToken", ".refreshToken"];

    public static bool IsSecret(string key)
        => Exact.Contains(key)
           || Suffixes.Any(suffix => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
           // The pending OAuth sign-in holds the PKCE verifier.
           || (key.StartsWith("oauth.", StringComparison.OrdinalIgnoreCase) && key.EndsWith(".pending", StringComparison.OrdinalIgnoreCase));
}
