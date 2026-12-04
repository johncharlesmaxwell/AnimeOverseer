using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

namespace AnimeOverseer.Server.Services;

/// <summary>
/// Runs before every page, API call and Blazor connection (static files are served earlier and stay public).
/// A request continues only when the visitor is signed in or comes from a network the owner trusts.
/// </summary>
public sealed class AccessGateMiddleware(RequestDelegate next)
{
    private static readonly PathString[] OpenPaths = ["/login", "/setup", "/auth", "/_framework", "/favicon.ico"];

    public async Task InvokeAsync(HttpContext context, AuthService auth)
    {
        if (OpenPaths.Any(path => context.Request.Path.StartsWithSegments(path)))
        {
            await next(context);
            return;
        }

        if (!await auth.HasAccountAsync())
        {
            Deny(context, "/setup");
            return;
        }

        if (context.User.Identity?.IsAuthenticated == true
            || await auth.IsTrustedAsync(context.Connection.RemoteIpAddress, context.Request.Headers))
        {
            await next(context);
            return;
        }

        Deny(context, "/login");
    }

    private static void Deny(HttpContext context, string page)
    {
        var request = context.Request;
        var wantsPage = HttpMethods.IsGet(request.Method)
                        && !request.Path.StartsWithSegments("/api")
                        && !request.Path.StartsWithSegments("/_blazor");
        if (!wantsPage)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var returnUrl = request.PathBase + request.Path + request.QueryString;
        var target = page == "/login" && returnUrl != "/"
            ? $"{request.PathBase}{page}?returnUrl={Uri.EscapeDataString(returnUrl)}"
            : $"{request.PathBase}{page}";
        context.Response.Redirect(target);
    }
}

public static class AuthEndpoints
{
    public const string RateLimitPolicy = "auth-forms";
    public const string CookieName = "AnimeOverseer.Auth";

    public static IServiceCollection AddAnimeOverseerAuth(this IServiceCollection services)
    {
        services.AddScoped<AuthService>();
        services.AddCascadingAuthenticationState();
        services.AddAuthorization();
        // Secure over HTTPS (including behind a TLS proxy, see Program.cs); plain-HTTP LAN use keeps working.
        services.AddAntiforgery(options => options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = CookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromDays(30);
                options.SlidingExpiration = true;
                options.LoginPath = "/login";
                options.LogoutPath = "/auth/logout";
                options.Events.OnValidatePrincipal = async context =>
                {
                    var auth = context.HttpContext.RequestServices.GetRequiredService<AuthService>();
                    if (context.Principal is null || !await auth.IsSessionCurrentAsync(context.Principal))
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }
                };
            });

        // Slows password guessing: ten attempts per address per five minutes across sign-in and setup.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
                await context.HttpContext.Response.WriteAsync("Too many sign-in attempts. Wait a few minutes and try again.", token);
            };
            options.AddPolicy(RateLimitPolicy, httpContext => RateLimitPartition.GetFixedWindowLimiter(
                httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
        });

        return services;
    }

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth").AllowAnonymous();

        group.MapPost("/login", async (HttpContext context, AuthService auth, [FromForm] string? username, [FromForm] string? password, [FromForm] string? returnUrl) =>
        {
            var principal = await auth.SignInAsync(username, password);
            if (principal is null)
                return Results.Redirect($"/login?error=invalid{ReturnQuery(returnUrl)}");

            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties { IsPersistent = true });
            return Results.LocalRedirect(SafeReturnUrl(returnUrl));
        }).RequireRateLimiting(RateLimitPolicy);

        group.MapPost("/setup", async (HttpContext context, AuthService auth, [FromForm] string? username, [FromForm] string? password, [FromForm] string? confirmPassword, [FromForm] string? bypassLocalNetwork) =>
        {
            if (await auth.HasAccountAsync()) return Results.Redirect("/login");
            if (!NetworkAccess.IsDirectPrivateRequest(context.Connection.RemoteIpAddress, context.Request.Headers))
                return Results.Redirect("/setup?error=remote");

            var error = await auth.CreateAccountAsync(username, password, confirmPassword);
            if (error is not null)
            {
                // Only an index into the known messages goes in the URL, so a crafted link cannot put its own text on the page.
                var code = Array.IndexOf(AuthService.CredentialMessages, error);
                return Results.Redirect($"/setup?error={(code >= 0 ? code.ToString() : "failed")}");
            }

            await auth.SaveAccessOptionsAsync(bypassLocalNetwork is "on" or "true", null);
            var principal = await auth.SignInAsync(username, password);
            if (principal is not null)
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties { IsPersistent = true });
            return Results.Redirect("/");
        }).RequireRateLimiting(RateLimitPolicy);

        group.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        });
    }

    /// <summary>Only same-site paths are allowed as a return address, so the sign-in page cannot be used as an open redirect.</summary>
    public static string SafeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl) || returnUrl[0] != '/') return "/";
        if (returnUrl.Length > 1 && (returnUrl[1] == '/' || returnUrl[1] == '\\')) return "/";
        if (returnUrl.Any(char.IsControl)) return "/";
        return returnUrl;
    }

    private static string ReturnQuery(string? returnUrl)
    {
        var safe = SafeReturnUrl(returnUrl);
        return safe == "/" ? string.Empty : $"&returnUrl={Uri.EscapeDataString(safe)}";
    }
}
