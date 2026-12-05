using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AnimeOverseer.Server.Data;
using AnimeOverseer.Server.Models;
using Microsoft.EntityFrameworkCore;

namespace AnimeOverseer.Server.Services;

public class MediaLibraryService(IServiceScopeFactory scopeFactory, IHttpClientFactory httpClientFactory)
{
    private LibraryTitles _sonarrTitles = LibraryTitles.Empty;
    private LibraryTitles _radarrTitles = LibraryTitles.Empty;
    private DateTime _lastRefreshed = DateTime.MinValue;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool IsInSonarr(string? title) => _sonarrTitles.ContainsExact(title);
    public bool IsInSonarr(Anime anime) => anime != null && _sonarrTitles.Matches(anime);

    public bool IsInRadarr(string? title) => _radarrTitles.ContainsExact(title);
    public bool IsInRadarr(Anime anime) => anime != null && _radarrTitles.Matches(anime);

    /// <param name="bareSequelNumbers">
    /// Also read a bare trailing number as a season ("Cyberpunk: Edgerunners 2", "Bumpkin III"),
    /// matching a library entry that names no season. Right for Sonarr, where later seasons live
    /// under one series; wrong for Radarr, where "Title 2" is its own movie.
    /// </param>
    internal static bool TitlesMatch(string title1, string title2, bool bareSequelNumbers = false)
    {
        if (string.IsNullOrWhiteSpace(title1) || string.IsNullOrWhiteSpace(title2))
            return false;

        var t1 = TitleNormalizer.Normalize(title1);
        var t2 = TitleNormalizer.Normalize(title2);

        if (t1 == t2)
            return true;

        // Only an explicit trailing season label may differ ("Season 2", "2nd Cour",
        // "The Final Season"...). General prefix matching made titles such as "Blue Lock"
        // match unrelated entries beginning with those words. A library entry with no
        // label covers every season; two labels must name the same season and part.
        var (base1, label1) = TitleNormalizer.SplitSeasonSuffix(t1);
        var (base2, label2) = TitleNormalizer.SplitSeasonSuffix(t2);
        if (base1.Length > 0 && base1 == base2)
            return label1 is null || label2 is null || label1 == label2;
        return bareSequelNumbers && (BareSequelOf(t1, t2) || BareSequelOf(t2, t1));
    }

    /// <summary>True when <paramref name="sequel"/> is <paramref name="series"/> with a bare season number added.</summary>
    private static bool BareSequelOf(string series, string sequel)
        => TitleNormalizer.SplitSeasonSuffix(series) is { Label: null } whole
            && TitleNormalizer.SplitBareSequelNumber(sequel) is { } bare
            && bare.Base.Length > 0 && bare.Base == whole.Base;

    /// <summary>
    /// Library titles indexed by their name without a trailing season label, so a lookup
    /// splits each anime title once instead of comparing it with every library title.
    /// Matches exactly what <see cref="TitlesMatch"/> accepts.
    /// </summary>
    internal sealed class LibraryTitles
    {
        public static readonly LibraryTitles Empty = new([]);

        private readonly bool _bareSequelNumbers;

        private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _normalized = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Installment?>> _labelsByBase = new(StringComparer.Ordinal);

        /// <param name="bareSequelNumbers">See <see cref="TitlesMatch"/>.</param>
        public LibraryTitles(IEnumerable<string> titles, bool bareSequelNumbers = false)
        {
            _bareSequelNumbers = bareSequelNumbers;
            foreach (var title in titles.Where(title => !string.IsNullOrWhiteSpace(title)).Select(title => title.Trim()))
            {
                _exact.Add(title);
                var normalized = TitleNormalizer.Normalize(title);
                if (normalized.Length == 0) continue;
                _normalized.Add(normalized);
                var (name, label) = TitleNormalizer.SplitSeasonSuffix(normalized);
                if (name.Length == 0) continue;
                if (!_labelsByBase.TryGetValue(name, out var labels)) _labelsByBase[name] = labels = [];
                labels.Add(label);
            }
        }

        public bool ContainsExact(string? title) => !string.IsNullOrWhiteSpace(title) && _exact.Contains(title.Trim());

        public bool Matches(Anime anime)
        {
            if (ContainsExact(anime.Title) || ContainsExact(anime.OriginalTitle)) return true;
            // A movie numbered "2" is not a season of the series.
            var bareSequelNumbers = _bareSequelNumbers && TitleNormalizer.Format(anime.Type) != "Movie";
            return GetTitles(anime).Any(title => Matches(title, bareSequelNumbers));
        }

        public bool Matches(string title) => Matches(title, _bareSequelNumbers);

        private bool Matches(string title, bool bareSequelNumbers)
        {
            var normalized = TitleNormalizer.Normalize(title);
            if (normalized.Length == 0) return false;
            if (_normalized.Contains(normalized)) return true;
            var (name, label) = TitleNormalizer.SplitSeasonSuffix(normalized);
            if (name.Length > 0 && _labelsByBase.TryGetValue(name, out var labels)
                && labels.Any(libraryLabel => libraryLabel is null || label is null || libraryLabel == label))
                return true;
            // "Edgerunners 2" is in the library when the whole "Edgerunners" series is.
            return bareSequelNumbers && TitleNormalizer.SplitBareSequelNumber(normalized) is { } bare
                && _labelsByBase.TryGetValue(bare.Base, out var seriesLabels) && seriesLabels.Contains(null);
        }
    }

    private static IReadOnlyList<string> GetTitles(Anime anime) =>
        new[] { anime.Title, anime.OriginalTitle }
            .Concat(anime.AlternativeTitles)
            .Concat(anime.TitleAliases.Select(alias => alias.Title))
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Select(title => title!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public async Task EnsureRefreshedAsync()
    {
        if ((DateTime.UtcNow - _lastRefreshed).TotalMinutes < 10) return;
        await _lock.WaitAsync();
        try
        {
            if ((DateTime.UtcNow - _lastRefreshed).TotalMinutes < 10) return;
            await using var scope = scopeFactory.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
            // SettingsService shares this scope's DbContext. Keeping these
            // lookups sequential avoids concurrent EF operations; the HTTP data
            // is already cached for ten minutes after the first lookup.
            await RefreshSonarrAsync(settings);
            await RefreshRadarrAsync(settings);
            _lastRefreshed = DateTime.UtcNow;
        }
        finally { _lock.Release(); }
    }

    public void Invalidate() => _lastRefreshed = DateTime.MinValue;

    private (DateTime LibraryVersion, DateTime BuiltAt, IReadOnlySet<int> Ids)? _libraryAnimeIds;
    private readonly SemaphoreSlim _libraryAnimeIdsLock = new(1, 1);

    /// <summary>
    /// IDs of catalogue anime that <see cref="IsInSonarr(Anime)"/> or <see cref="IsInRadarr(Anime)"/>
    /// would mark on a dashboard card, so the dashboard can filter by library in its query.
    /// Cards carry no title aliases, so neither does this match. Rebuilt when the library
    /// refreshes, or after two minutes so newly synced anime are picked up.
    /// </summary>
    public async Task<IReadOnlySet<int>> GetLibraryAnimeIdsAsync()
    {
        await EnsureRefreshedAsync();
        if (CachedLibraryAnimeIds() is { } ids) return ids;

        // Pages loading together would otherwise each rebuild the set.
        await _libraryAnimeIdsLock.WaitAsync();
        try
        {
            if (CachedLibraryAnimeIds() is { } built) return built;
            var version = _lastRefreshed;
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
            var rows = await db.Animes.AsNoTracking()
                .Select(anime => new Anime { Id = anime.Id, Title = anime.Title, OriginalTitle = anime.OriginalTitle, Type = anime.Type })
                .ToListAsync();
            var (sonarr, radarr) = (_sonarrTitles, _radarrTitles);
            ids = rows.Where(anime => sonarr.Matches(anime) || radarr.Matches(anime)).Select(anime => anime.Id).ToHashSet();
            _libraryAnimeIds = (version, DateTime.UtcNow, ids);
            return ids;
        }
        finally { _libraryAnimeIdsLock.Release(); }
    }

    private IReadOnlySet<int>? CachedLibraryAnimeIds() =>
        _libraryAnimeIds is { } cached && cached.LibraryVersion == _lastRefreshed && DateTime.UtcNow - cached.BuiltAt < TimeSpan.FromMinutes(2)
            ? cached.Ids
            : null;

    private async Task RefreshSonarrAsync(SettingsService settings)
    {
        try
        {
            var url = await settings.GetAsync("sonarr.url");
            var key = await settings.GetAsync("sonarr.apikey");
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return;

            url = IntegrationUrl.NormalizeOrNull(url);
            if (url is null) return;
            using var client = httpClientFactory.CreateClient(IntegrationUrl.HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.Add("X-Api-Key", key);

            var resp = await client.GetAsync($"{url}/api/v3/series");
            if (!resp.IsSuccessStatusCode) return;

            var arr = await resp.Content.ReadFromJsonAsync<JsonArray>();
            if (arr == null) return;

            _sonarrTitles = new LibraryTitles(arr.OfType<JsonObject>().Select(item => item["title"]?.GetValue<string>() ?? string.Empty), bareSequelNumbers: true);
        }
        catch { /* silently ignore — indicator simply won't show if Sonarr is unreachable */ }
    }

    private async Task RefreshRadarrAsync(SettingsService settings)
    {
        try
        {
            var url = await settings.GetAsync("radarr.url");
            var key = await settings.GetAsync("radarr.apikey");
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return;

            url = IntegrationUrl.NormalizeOrNull(url);
            if (url is null) return;
            using var client = httpClientFactory.CreateClient(IntegrationUrl.HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.Add("X-Api-Key", key);

            var resp = await client.GetAsync($"{url}/api/v3/movie");
            if (!resp.IsSuccessStatusCode) return;

            var arr = await resp.Content.ReadFromJsonAsync<JsonArray>();
            if (arr == null) return;

            _radarrTitles = new LibraryTitles(arr.OfType<JsonObject>().Select(item => item["title"]?.GetValue<string>() ?? string.Empty));
        }
        catch { /* silently ignore */ }
    }

}
