using AnimeOverseer.Server.Models;
using AnimeOverseer.Server.Services;
using AnimeOverseer.Server.Tests.TestInfrastructure;
using Xunit;

namespace AnimeOverseer.Server.Tests;

/// <summary>Dashboard quick filters and In Library conditions run in the SQLite query.</summary>
public sealed class DashboardScopeQueryTests : SqliteIntegrationTestBase
{
    [Fact]
    public async Task In_library_condition_is_applied_in_the_query_inside_an_or_group()
    {
        await using var db = CreateDb();
        var (owned, other, ecchi) = await SeedAsync(db);
        var filters = new FilterState
        {
            Groups =
            [
                new FilterGroup
                {
                    Logic = GroupLogic.Or,
                    Conditions =
                    [
                        new FilterCondition { Field = FilterField.InLibrary, Operator = FilterOperator.Equals, Value = "true" },
                        new FilterCondition { Field = FilterField.Title, Operator = FilterOperator.Equals, Value = "Ecchi Show" }
                    ]
                }
            ]
        };

        var results = await CreateCache(db).GetFilteredAsync(filters, 0, 10, new AnimeScope { LibraryAnimeIds = [owned.Id] });

        Assert.Equal([owned.Id, ecchi.Id], results.Select(a => a.Id).Order());
        Assert.DoesNotContain(results, a => a.Id == other.Id);
    }

    [Fact]
    public async Task Not_in_library_condition_excludes_library_anime()
    {
        await using var db = CreateDb();
        var (owned, other, ecchi) = await SeedAsync(db);
        var filters = new FilterState
        {
            Groups = [new FilterGroup { Conditions = [new FilterCondition { Field = FilterField.InLibrary, Operator = FilterOperator.Equals, Value = "no" }] }]
        };

        var results = await CreateCache(db).GetFilteredAsync(filters, 0, 10, new AnimeScope { LibraryAnimeIds = [owned.Id] });

        Assert.Equal([other.Id, ecchi.Id], results.Select(a => a.Id).Order());
    }

    [Fact]
    public async Task Quick_filters_page_already_filtered_rows()
    {
        await using var db = CreateDb();
        var (owned, other, ecchi) = await SeedAsync(db);
        var cache = CreateCache(db);
        var nsfw = new AnimeScope { NsfwGenres = ["ecchi"] }; // names match case-insensitively

        var onlyLibrary = await cache.GetRecentAsync(0, 10, nsfw with { Library = TriFilter.Only, LibraryAnimeIds = [owned.Id] });
        var hideLibrary = await cache.GetRecentAsync(0, 10, nsfw with { Library = TriFilter.Hide, LibraryAnimeIds = [owned.Id] });
        var hideNsfw = await cache.GetRecentAsync(0, 10, nsfw with { Nsfw = TriFilter.Hide });
        var onlyNsfw = await cache.GetRecentAsync(0, 10, nsfw with { Nsfw = TriFilter.Only });

        Assert.Equal([owned.Id], onlyLibrary.Select(a => a.Id));
        Assert.Equal([other.Id, ecchi.Id], hideLibrary.Select(a => a.Id).Order());
        Assert.Equal([owned.Id, other.Id], hideNsfw.Select(a => a.Id).Order());
        Assert.Equal([ecchi.Id], onlyNsfw.Select(a => a.Id));
    }

    private static async Task<(Anime Owned, Anime Other, Anime Ecchi)> SeedAsync(Data.AnimeDbContext db)
    {
        var season = await AddSeasonAsync(db);
        var genre = new Genre { Name = "Ecchi" };
        db.Genres.Add(genre);
        var owned = new Anime { Title = "Owned Show", SeasonId = season.Id, StartDate = DateTime.UtcNow };
        var other = new Anime { Title = "Other Show", SeasonId = season.Id, StartDate = DateTime.UtcNow.AddDays(-1) };
        var ecchi = new Anime { Title = "Ecchi Show", SeasonId = season.Id, StartDate = DateTime.UtcNow.AddDays(-2) };
        db.Animes.AddRange(owned, other, ecchi);
        await db.SaveChangesAsync();
        db.Set<AnimeGenre>().Add(new AnimeGenre { AnimeId = ecchi.Id, GenreId = genre.Id });
        await db.SaveChangesAsync();
        return (owned, other, ecchi);
    }
}
