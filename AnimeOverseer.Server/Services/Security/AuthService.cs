using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace AnimeOverseer.Server.Services;

public sealed record AccessOptions(bool BypassLocalNetwork, string TrustedNetworks);

public enum AccountResetResult { NotRequested, Reset, AlreadyApplied }

/// <summary>
/// The single administrator account and the "no sign-in needed from these networks" options.
/// Everything is stored in AppSettings; the password is kept only as an ASP.NET Core Identity hash.
/// </summary>
public class AuthService(SettingsService settings, IConfiguration configuration)
{
    public const string UsernameKey = "auth.username";
    public const string PasswordHashKey = "auth.passwordHash";
    public const string StampKey = "auth.stamp";
    public const string BypassLocalNetworkKey = "auth.bypassLocalNetwork";
    public const string TrustedNetworksKey = "auth.trustedNetworks";
    public const string ResetAppliedKey = "auth.resetApplied";
    public const string StampClaim = "ao:stamp";

    public const int MinimumPasswordLength = 8;
    private const int MaximumPasswordLength = 256;
    private const int MaximumUsernameLength = 64;

    private static readonly PasswordHasher<string> Hasher = new();
    private static readonly SemaphoreSlim AccountLock = new(1, 1);
    // Verified when the user name is wrong so a miss takes as long as a wrong password.
    private static readonly string DummyHash = Hasher.HashPassword(string.Empty, Guid.NewGuid().ToString());

    public async Task<bool> HasAccountAsync() => !string.IsNullOrEmpty(await settings.GetAsync(PasswordHashKey));

    public Task<string?> GetUsernameAsync() => settings.GetAsync(UsernameKey);

    /// <summary>
    /// Handles Auth:Reset (the Auth__Reset env var). The first start with it set deletes the account and ends every
    /// session; later starts with it still set do nothing, so forgetting to remove it cannot repeatedly wipe the account
    /// and reopen the setup page. A start without it re-arms the reset. Access options are kept.
    /// </summary>
    public async Task<AccountResetResult> ApplyConfiguredResetAsync()
    {
        var requested = bool.TryParse(configuration["Auth:Reset"], out var reset) && reset;
        var alreadyApplied = !string.IsNullOrEmpty(await settings.GetAsync(ResetAppliedKey));

        if (!requested)
        {
            if (alreadyApplied) await settings.SetAsync(ResetAppliedKey, null);
            return AccountResetResult.NotRequested;
        }

        if (alreadyApplied) return AccountResetResult.AlreadyApplied;

        await AccountLock.WaitAsync();
        try
        {
            await settings.SetAsync(UsernameKey, null);
            await settings.SetAsync(PasswordHashKey, null);
            await settings.SetAsync(StampKey, null);
            await settings.SetAsync(ResetAppliedKey, DateTime.UtcNow.ToString("O"));
        }
        finally { AccountLock.Release(); }
        return AccountResetResult.Reset;
    }

    /// <summary>Creates the account from Auth:Username / Auth:Password (e.g. Auth__Username env vars) when none exists.</summary>
    public async Task SeedFromConfigurationAsync()
    {
        var username = configuration["Auth:Username"];
        var password = configuration["Auth:Password"];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)) return;
        if (await HasAccountAsync()) return;
        var error = await CreateAccountAsync(username, password, password);
        if (error is not null) throw new InvalidOperationException($"Auth:Username / Auth:Password could not be used: {error}");
    }

    private static readonly string UsernameRequired = "Enter a user name.";
    private static readonly string UsernameTooLong = $"Use a user name of at most {MaximumUsernameLength} characters.";
    private static readonly string UsernameInvalid = "The user name contains characters that are not allowed.";
    private static readonly string PasswordTooShort = $"Use a password of at least {MinimumPasswordLength} characters.";
    private static readonly string PasswordTooLong = $"Use a password of at most {MaximumPasswordLength} characters.";
    private static readonly string PasswordsDiffer = "The passwords do not match.";
    private static readonly string AccountExists = "An account already exists.";

    /// <summary>Every message account creation can return; the setup page refers to them by index.</summary>
    public static readonly string[] CredentialMessages =
        [UsernameRequired, UsernameTooLong, UsernameInvalid, PasswordTooShort, PasswordTooLong, PasswordsDiffer, AccountExists];

    public static string? ValidateCredentials(string? username, string? password, string? confirmPassword)
    {
        var name = username?.Trim() ?? string.Empty;
        if (name.Length == 0) return UsernameRequired;
        if (name.Length > MaximumUsernameLength) return UsernameTooLong;
        if (name.Any(char.IsControl)) return UsernameInvalid;
        return ValidateNewPassword(password, confirmPassword);
    }

    public static string? ValidateNewPassword(string? password, string? confirmPassword)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength) return PasswordTooShort;
        if (password.Length > MaximumPasswordLength) return PasswordTooLong;
        if (password != confirmPassword) return PasswordsDiffer;
        return null;
    }

    /// <summary>Creates the administrator account. Returns an error message, or null on success.</summary>
    public async Task<string?> CreateAccountAsync(string? username, string? password, string? confirmPassword)
    {
        var error = ValidateCredentials(username, password, confirmPassword);
        if (error is not null) return error;

        await AccountLock.WaitAsync();
        try
        {
            if (await HasAccountAsync()) return AccountExists;
            var name = username!.Trim();
            await settings.SetAsync(UsernameKey, name);
            await settings.SetAsync(PasswordHashKey, Hasher.HashPassword(name, password!));
            await settings.SetAsync(StampKey, NewStamp());
            return null;
        }
        finally { AccountLock.Release(); }
    }

    /// <summary>Returns a principal for valid credentials, or null.</summary>
    public async Task<ClaimsPrincipal?> SignInAsync(string? username, string? password)
    {
        var storedName = await settings.GetAsync(UsernameKey);
        var storedHash = await settings.GetAsync(PasswordHashKey);
        if (string.IsNullOrEmpty(storedName) || string.IsNullOrEmpty(storedHash) || string.IsNullOrEmpty(password))
            return null;

        var nameMatches = string.Equals(username?.Trim(), storedName, StringComparison.OrdinalIgnoreCase);
        var result = Hasher.VerifyHashedPassword(storedName, nameMatches ? storedHash : DummyHash, password);
        if (!nameMatches || result == PasswordVerificationResult.Failed) return null;

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
            await settings.SetAsync(PasswordHashKey, Hasher.HashPassword(storedName, password));

        return await CreatePrincipalAsync(storedName);
    }

    /// <summary>Changes the password and signs out every existing session. Returns an error message, or null.</summary>
    public async Task<string?> ChangePasswordAsync(string? currentPassword, string? newPassword, string? confirmPassword)
    {
        var storedName = await settings.GetAsync(UsernameKey);
        if (string.IsNullOrEmpty(storedName) || await SignInAsync(storedName, currentPassword) is null)
            return "The current password is not correct.";

        var error = ValidateNewPassword(newPassword, confirmPassword);
        if (error is not null) return error;

        await settings.SetAsync(PasswordHashKey, Hasher.HashPassword(storedName, newPassword!));
        await settings.SetAsync(StampKey, NewStamp());
        return null;
    }

    /// <summary>A sign-in cookie stays valid only while the account name and security stamp it carries are current.</summary>
    public async Task<bool> IsSessionCurrentAsync(ClaimsPrincipal principal)
    {
        var storedName = await settings.GetAsync(UsernameKey);
        var stamp = await settings.GetAsync(StampKey);
        if (string.IsNullOrEmpty(storedName) || string.IsNullOrEmpty(stamp)) return false;

        var claimedStamp = principal.FindFirstValue(StampClaim) ?? string.Empty;
        return string.Equals(principal.Identity?.Name, storedName, StringComparison.Ordinal)
               && CryptographicOperations.FixedTimeEquals(
                   System.Text.Encoding.UTF8.GetBytes(claimedStamp),
                   System.Text.Encoding.UTF8.GetBytes(stamp));
    }

    public async Task<AccessOptions> GetAccessOptionsAsync()
        => new(
            bool.TryParse(await settings.GetAsync(BypassLocalNetworkKey), out var bypass) && bypass,
            await settings.GetAsync(TrustedNetworksKey) ?? string.Empty);

    /// <summary>Saves the network bypass options. Returns an error message, or null.</summary>
    public async Task<string?> SaveAccessOptionsAsync(bool bypassLocalNetwork, string? trustedNetworks)
    {
        if (!NetworkAccess.TryParseNetworks(trustedNetworks, out var networks, out var error)) return error;
        await settings.SetAsync(BypassLocalNetworkKey, bypassLocalNetwork.ToString());
        await settings.SetAsync(TrustedNetworksKey, string.Join('\n', networks.Select(network => network.ToString())));
        return null;
    }

    public async Task<bool> IsTrustedAsync(IPAddress? remoteAddress, IHeaderDictionary headers)
    {
        var options = await GetAccessOptionsAsync();
        if (!options.BypassLocalNetwork && string.IsNullOrWhiteSpace(options.TrustedNetworks)) return false;
        NetworkAccess.TryParseNetworks(options.TrustedNetworks, out var networks, out _);
        return NetworkAccess.IsTrusted(remoteAddress, headers, options.BypassLocalNetwork, networks);
    }

    private async Task<ClaimsPrincipal> CreatePrincipalAsync(string username)
    {
        var stamp = await settings.GetAsync(StampKey);
        if (string.IsNullOrEmpty(stamp))
        {
            stamp = NewStamp();
            await settings.SetAsync(StampKey, stamp);
        }

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, username), new Claim(StampClaim, stamp)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
