namespace AnimeOverseer.Server.Services;

/// <summary>A three-way quick filter: no filter, exclude the matches, or keep only the matches.</summary>
public enum TriFilter { All, Hide, Only }

/// <summary>
/// Dashboard quick filters applied in the database query, so a page of results is
/// already filtered rather than trimmed after loading.
/// </summary>
public sealed record AnimeScope
{
    public TriFilter Library { get; init; } = TriFilter.All;

    /// <summary>
    /// IDs of catalogue anime found in Sonarr or Radarr; null when not loaded. Used by
    /// <see cref="Library"/> and by In Library conditions in a filter.
    /// </summary>
    public IReadOnlyCollection<int>? LibraryAnimeIds { get; init; }

    public TriFilter Nsfw { get; init; } = TriFilter.All;
    public IReadOnlyCollection<string> NsfwGenres { get; init; } = [];
    public IReadOnlyCollection<string> NsfwThemes { get; init; } = [];

    public bool IsActive => Library != TriFilter.All || Nsfw != TriFilter.All;
}
