using AnimeOverseer.Server.Models;
using AnimeOverseer.Server.Services;
using Xunit;

namespace AnimeOverseer.Server.Tests;

public class NsfwFilterSettingsTests
{
    [Fact]
    public void Matches_uses_genres_and_themes_case_insensitively()
    {
        var anime = new Anime
        {
            AnimeGenres = [new() { Genre = new() { Name = "Ecchi" } }],
            AnimeThemes = [new() { Theme = new() { Name = "Nudity" } }]
        };

        Assert.True(NsfwFilterSettings.Matches(anime, ["ecchi"], []));
        Assert.True(NsfwFilterSettings.Matches(anime, [], ["nudity"]));
        Assert.False(NsfwFilterSettings.Matches(anime, ["Hentai"], ["Harem"]));
    }

    [Fact]
    public void CreateExclusionFilter_excludes_anime_with_any_nsfw_tag()
    {
        var filter = NsfwFilterSettings.CreateExclusionFilter(["Hentai", "Ecchi"], ["Nudity"]);
        var clean = new Anime { AnimeGenres = [new() { Genre = new() { Name = "Action" } }] };
        var genreTagged = new Anime { AnimeGenres = [new() { Genre = new() { Name = "ecchi" } }] };
        var themeTagged = new Anime { AnimeThemes = [new() { Theme = new() { Name = "Nudity" } }] };

        Assert.Equal([clean], FilterEngine.Apply([clean, genreTagged, themeTagged], filter));
    }

    [Fact]
    public void CreateExclusionFilter_is_inactive_without_terms()
    {
        Assert.False(NsfwFilterSettings.CreateExclusionFilter([], []).IsActive);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void ReadFlag_defaults_to_excluding_nsfw(string? value, bool expected)
    {
        Assert.Equal(expected, NsfwFilterSettings.ReadFlag(value));
    }

    [Fact]
    public void FromLines_removes_empty_and_duplicate_entries()
    {
        Assert.Equal(["Ecchi", "Hentai"], NsfwFilterSettings.FromLines(" Hentai\r\n\r\nEcchi\nHentai "));
    }
}
