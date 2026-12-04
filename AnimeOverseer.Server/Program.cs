using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using AnimeOverseer.Server;
using AnimeOverseer.Server.BackgroundServices;
using AnimeOverseer.Server.Data;
using AnimeOverseer.Server.Models;
using AnimeOverseer.Server.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var sqlitePragmas = new SqlitePragmaInterceptor();
builder.Services.AddDbContext<AnimeDbContext>(options =>
    options.UseSqlite(SqliteConnectionSetup.Normalize(builder.Configuration.GetConnectionString("DefaultConnection")))
        .AddInterceptors(sqlitePragmas));
builder.Services.AddMemoryCache();

// Sign-in cookies are encrypted with Data Protection keys. Keep them beside the database so a container
// update (which replaces everything outside the data volume) does not sign everyone out.
builder.Services.AddDataProtection()
    .SetApplicationName("AnimeOverseer")
    .PersistKeysToFileSystem(new DirectoryInfo(DataProtectionKeyDirectory(builder)));
builder.Services.AddAnimeOverseerAuth();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowReactApp", policy =>
    {
        policy.WithOrigins("http://localhost:5173", "http://localhost:5000")
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// Calls that carry a media-server API key never follow redirects; see IntegrationUrl.HttpClientName.
builder.Services.AddHttpClient(IntegrationUrl.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<AniListApiService>();
builder.Services.AddHttpClient<JikanApiService>();
builder.Services.AddHttpClient<MyAnimeListApiService>();
builder.Services.AddHttpClient<AnimeScheduleApiService>();
// Retained only so legacy Kitsu enrichment jobs can finish; it is not a catalogue source.
builder.Services.AddHttpClient<KitsuApiService>();
builder.Services.AddScoped<AnimeCacheService>();
builder.Services.AddScoped<AnimeReviewService>();
builder.Services.AddScoped<IAnimeDataSource>(sp => sp.GetRequiredService<AnimeCacheService>());
builder.Services.AddSingleton<ImageCacheService>();
builder.Services.AddScoped<StorageUsageService>();
builder.Services.AddScoped<SettingsService>();
builder.Services.AddScoped<CollectionService>();
builder.Services.AddScoped<CollectionDragService>();
builder.Services.AddScoped<MediaRequestService>();
builder.Services.AddSingleton<MediaLibraryService>();
builder.Services.AddSingleton<SyncJobTrigger>();
builder.Services.AddScoped<SyncJobService>();
builder.Services.AddScoped<IntegrationScheduleService>();
builder.Services.AddScoped<SyncService>();
builder.Services.AddHostedService<SyncJobRunnerService>();
builder.Services.AddHostedService<IntegrationScheduleServiceWorker>();
builder.Services.AddHostedService<DatabaseMaintenanceService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

// Static files (styles, scripts, cached cover art) stay public; everything after the gate needs a
// signed-in user or a request from a trusted network.
// Behind a TLS reverse proxy the app itself sees plain HTTP. Taking the proxy's word for the scheme makes the
// sign-in and antiforgery cookies Secure there. Only the scheme is taken: the remote address is left alone
// so local-network trust still treats proxied requests as remote (see NetworkAccess).
app.Use((context, next) =>
{
    if (!context.Request.IsHttps && NetworkAccess.ForwardedOverHttps(context.Request.Headers))
        context.Request.Scheme = Uri.UriSchemeHttps;
    return next(context);
});
app.UseStaticFiles();
app.UseCors("AllowReactApp");
app.UseAuthentication();
app.UseMiddleware<AccessGateMiddleware>();
app.UseRateLimiter();
app.UseAntiforgery();
app.UseAuthorization();
app.MapAuthEndpoints();
app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
    // WAL permits readers to continue while the catalogue sync commits a batch.
    // SqliteConnectionSetup adds a busy timeout so brief writer contention retries
    // rather than immediately surfacing as "database is locked".
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    await db.Database.MigrateAsync();

    if (!db.Genres.Any())
    {
        var genres = new[] { "Action", "Adventure", "Comedy", "Drama", "Fantasy", "Horror", "Mystery", "Romance", "Sci-Fi", "Slice of Life", "Sports", "Supernatural", "Thriller" };
        foreach (var name in genres)
            db.Genres.Add(new Genre { Name = name });
        await db.SaveChangesAsync();
    }

    var settingsLogger = scope.ServiceProvider.GetRequiredService<ILogger<SettingsService>>();
    var (encryptedSecrets, unreadableSecrets) = await scope.ServiceProvider.GetRequiredService<SettingsService>().EncryptStoredSecretsAsync();
    if (encryptedSecrets > 0)
        settingsLogger.LogInformation("Encrypted {Count} saved API keys and tokens that were stored as plain text.", encryptedSecrets);
    if (unreadableSecrets > 0)
        settingsLogger.LogWarning("{Count} saved API keys or tokens cannot be decrypted because the Data Protection keys changed. Enter them again in Settings.", unreadableSecrets);

    var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<AuthService>>();
    switch (await authService.ApplyConfiguredResetAsync())
    {
        case AccountResetResult.Reset:
            startupLogger.LogWarning("Auth__Reset is set: the account was deleted and every session signed out. Create a new account on the setup page, then remove Auth__Reset.");
            break;
        case AccountResetResult.AlreadyApplied:
            startupLogger.LogWarning("Auth__Reset is still set but was already applied, so it was ignored. Remove it; to reset again, start once without it and then with it.");
            break;
    }
    await authService.SeedFromConfigurationAsync();

    var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
    Directory.CreateDirectory(Path.Combine(env.WebRootPath, "images", "cache"));
}

app.Run();

static string DataProtectionKeyDirectory(WebApplicationBuilder builder)
{
    var configured = builder.Configuration["DataProtection:KeyDirectory"];
    if (!string.IsNullOrWhiteSpace(configured)) return configured;

    var dataSource = new SqliteConnectionStringBuilder(
        builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=animeoverseer.db").DataSource;
    var databasePath = string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:"
        ? Path.Combine(builder.Environment.ContentRootPath, "animeoverseer.db")
        : Path.IsPathFullyQualified(dataSource) ? dataSource : Path.Combine(builder.Environment.ContentRootPath, dataSource);
    return Path.Combine(Path.GetDirectoryName(databasePath)!, "dataprotection-keys");
}
