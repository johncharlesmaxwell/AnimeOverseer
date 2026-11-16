using System.Net;
using System.Text;
using AnimeOverseer.Server.Models;
using AnimeOverseer.Server.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AnimeOverseer.Server.Tests;

[Collection(AniListRateGateCollection.Name)]
public sealed class RelationsBatchSyncTests : SqliteIntegrationTestBase
{
    [Fact]
    public async Task Batch_fetches_edges_once_imports_only_missing_anime_and_marks_roots_synced()
    {
        await using var db = CreateDb();
        var season = await AddSeasonAsync(db);
        var alpha = new Anime { AniListId = 10, MALId = 110, Title = "Alpha", SeasonId = season.Id };
        var bravo = new Anime { AniListId = 20, MALId = 120, Title = "Bravo", SeasonId = season.Id };
        var charlie = new Anime { AniListId = 30, MALId = 130, Title = "Charlie", SeasonId = season.Id };
        db.Animes.AddRange(alpha, bravo, charlie);
        await db.SaveChangesAsync();
        var alphaModifiedAt = alpha.ModifiedAt;
        var handler = new RelationsHandler();
        var cache = CreateCache(db, handler);
        var processed = new List<(int Id, Exception? Error)>();

        await cache.FetchAndStoreRelationsBatchAsync([alpha.Id, bravo.Id], (id, error) =>
        {
            processed.Add((id, error));
            return Task.CompletedTask;
        });

        Assert.Equal([(alpha.Id, (Exception?)null), (bravo.Id, null)], processed);
        // One relations request for both roots, one full fetch for the one missing title.
        Assert.Equal(2, handler.AniListRequests.Count);
        Assert.Contains("id_in", handler.AniListRequests[1]);
        Assert.Contains("40", handler.AniListRequests[1]);
        Assert.DoesNotContain("30", handler.AniListRequests[1]);

        db.ChangeTracker.Clear();
        Assert.Equal(4, await db.Animes.CountAsync());
        Assert.False(await db.Animes.AnyAsync(anime => anime.AniListId == 50)); // manga node is not an anime
        var delta = await db.Animes.SingleAsync(anime => anime.AniListId == 40);
        Assert.Equal(season.Id, delta.SeasonId);

        var links = await db.CachedAnimeRelations.OrderBy(link => link.RootMalId).ThenBy(link => link.RelatedMalId)
            .Select(link => new { link.RootMalId, link.RelatedMalId, link.RelationType }).ToListAsync();
        Assert.Equal(
            [new { RootMalId = 110, RelatedMalId = 130, RelationType = "Sequel" },
             new { RootMalId = 110, RelatedMalId = 140, RelationType = "Prequel" },
             new { RootMalId = 120, RelatedMalId = 140, RelationType = "Side Story" }],
            links);

        var roots = await db.Animes.Where(anime => anime.Id == alpha.Id || anime.Id == bravo.Id).ToListAsync();
        Assert.All(roots, root => Assert.NotNull(root.RelationsSyncedAt));
        Assert.Equal(alphaModifiedAt, roots.Single(root => root.Id == alpha.Id).ModifiedAt);
    }

    [Fact]
    public async Task A_jikan_outage_fails_the_root_and_leaves_it_due()
    {
        await using var db = CreateDb();
        var season = await AddSeasonAsync(db);
        var alpha = new Anime { AniListId = 10, MALId = 110, Title = "Alpha", SeasonId = season.Id };
        db.Animes.Add(alpha);
        await db.SaveChangesAsync();
        var cache = CreateCache(db, new RelationsHandler { JikanStatus = HttpStatusCode.BadRequest });
        var processed = new List<(int Id, Exception? Error)>();

        await cache.FetchAndStoreRelationsBatchAsync([alpha.Id], (id, error) =>
        {
            processed.Add((id, error));
            return Task.CompletedTask;
        });

        Assert.IsType<HttpRequestException>(Assert.Single(processed).Error);
        db.ChangeTracker.Clear();
        Assert.Null((await db.Animes.SingleAsync(anime => anime.Id == alpha.Id)).RelationsSyncedAt);
    }

    private sealed class RelationsHandler : HttpMessageHandler
    {
        public List<string> AniListRequests { get; } = [];
        public HttpStatusCode JikanStatus { get; init; } = HttpStatusCode.OK;

        private const string RelationsResponse = """
            {"data":{"Page":{"pageInfo":{"hasNextPage":false},"media":[
              {"id":10,"relations":{"edges":[
                {"relationType":"SEQUEL","node":{"id":30,"idMal":130,"type":"ANIME","title":{"romaji":"Charlie","english":null,"native":null}}},
                {"relationType":"PREQUEL","node":{"id":40,"idMal":140,"type":"ANIME","title":{"romaji":"Delta","english":null,"native":null}}},
                {"relationType":"ADAPTATION","node":{"id":50,"idMal":999,"type":"MANGA","title":{"romaji":"Alpha Manga","english":null,"native":null}}}]}},
              {"id":20,"relations":{"edges":[
                {"relationType":"SIDE_STORY","node":{"id":40,"idMal":140,"type":"ANIME","title":{"romaji":"Delta","english":null,"native":null}}}]}}]}}}
            """;

        private const string FullFetchResponse = """
            {"data":{"Page":{"pageInfo":{"hasNextPage":false},"media":[
              {"id":40,"idMal":140,"title":{"romaji":"Delta","english":null,"native":null},"coverImage":{"large":null}}]}}}
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host == "graphql.anilist.co")
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                AniListRequests.Add(body);
                return Json(body.Contains("idMal type title") ? RelationsResponse : FullFetchResponse);
            }
            if (request.RequestUri?.Host == "api.jikan.moe")
            {
                if (JikanStatus != HttpStatusCode.OK) return new HttpResponseMessage(JikanStatus);
                return request.RequestUri.AbsolutePath == "/v4/anime/110/relations"
                    ? Json("""{"data":[{"relation":"Sequel","entry":[{"mal_id":130,"type":"anime","name":"Charlie"}]}]}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
