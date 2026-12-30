using System.Text.Json;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

public class ArtworkPickTests
{
    // A textless image with the most votes, an English one and a French one:
    // the shape TMDB returns for a typical title.
    private const string Images = """
        {
          "posters": [
            { "file_path": "/textless.jpg", "iso_639_1": null, "vote_average": 9.0 },
            { "file_path": "/english.jpg", "iso_639_1": "en", "vote_average": 5.0 },
            { "file_path": "/french.jpg", "iso_639_1": "fr", "vote_average": 10.0 }
          ],
          "backdrops": [
            { "file_path": "/english-bg.jpg", "iso_639_1": "en", "vote_average": 9.0 },
            { "file_path": "/textless-bg.jpg", "iso_639_1": null, "vote_average": 5.0 }
          ]
        }
        """;

    private static JsonElement Root(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Poster_prefers_the_English_one_with_the_title()
    {
        Assert.Equal("/english.jpg", ArtworkFetchService.PickBestImage(Root(Images), "posters", preferTitled: true));
    }

    [Fact]
    public void Fanart_prefers_the_textless_one()
    {
        Assert.Equal("/textless-bg.jpg", ArtworkFetchService.PickBestImage(Root(Images), "backdrops", preferTitled: false));
    }

    [Fact]
    public void Poster_falls_back_to_textless_when_there_is_no_English_one()
    {
        const string json = """
            { "posters": [
              { "file_path": "/french.jpg", "iso_639_1": "fr", "vote_average": 10.0 },
              { "file_path": "/textless.jpg", "iso_639_1": null, "vote_average": 1.0 }
            ] }
            """;
        Assert.Equal("/textless.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
    }

    [Fact]
    public void Highest_voted_wins_within_the_same_language()
    {
        const string json = """
            { "posters": [
              { "file_path": "/en-low.jpg", "iso_639_1": "en", "vote_average": 4.0 },
              { "file_path": "/en-high.jpg", "iso_639_1": "en", "vote_average": 7.5 }
            ] }
            """;
        Assert.Equal("/en-high.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
    }

    [Fact]
    public void Missing_array_gives_nothing()
    {
        Assert.Null(ArtworkFetchService.PickBestImage(Root("{}"), "posters", preferTitled: true));
    }

    [Fact]
    public void Fanart_falls_back_to_English_when_there_is_no_textless_one()
    {
        const string json = """
            { "backdrops": [
              { "file_path": "/french-bg.jpg", "iso_639_1": "fr", "vote_average": 9.0 },
              { "file_path": "/english-bg.jpg", "iso_639_1": "en", "vote_average": 2.0 }
            ] }
            """;
        Assert.Equal("/english-bg.jpg", ArtworkFetchService.PickBestImage(Root(json), "backdrops", preferTitled: false));
    }

    [Fact]
    public void With_only_other_languages_the_highest_voted_wins()
    {
        const string json = """
            { "posters": [
              { "file_path": "/french.jpg", "iso_639_1": "fr", "vote_average": 3.0 },
              { "file_path": "/german.jpg", "iso_639_1": "de", "vote_average": 8.0 }
            ] }
            """;
        Assert.Equal("/german.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
        Assert.Equal("/german.jpg", ArtworkFetchService.PickBestImage(Root(json.Replace("posters", "backdrops", System.StringComparison.Ordinal)), "backdrops", preferTitled: false));
    }

    [Fact]
    public void An_empty_language_code_counts_as_textless()
    {
        const string json = """
            { "posters": [
              { "file_path": "/french.jpg", "iso_639_1": "fr", "vote_average": 10.0 },
              { "file_path": "/blank.jpg", "iso_639_1": "", "vote_average": 1.0 }
            ] }
            """;
        Assert.Equal("/blank.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
        Assert.Equal("/blank.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: false));
    }

    [Fact]
    public void A_missing_vote_counts_as_zero()
    {
        const string json = """
            { "posters": [
              { "file_path": "/no-vote.jpg", "iso_639_1": "en" },
              { "file_path": "/low-vote.jpg", "iso_639_1": "en", "vote_average": 0.5 }
            ] }
            """;
        Assert.Equal("/low-vote.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
        Assert.Equal("/no-vote.jpg", ArtworkFetchService.PickBestImage(Root("""{ "posters": [ { "file_path": "/no-vote.jpg", "iso_639_1": "en" } ] }"""), "posters", preferTitled: true));
    }

    [Fact]
    public void On_equal_scores_the_first_one_wins()
    {
        const string json = """
            { "posters": [
              { "file_path": "/first.jpg", "iso_639_1": "en", "vote_average": 5.0 },
              { "file_path": "/second.jpg", "iso_639_1": "en", "vote_average": 5.0 }
            ] }
            """;
        Assert.Equal("/first.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
    }

    [Fact]
    public void Entries_of_the_wrong_shape_are_skipped()
    {
        const string json = """
            { "posters": [
              "not an object",
              { "file_path": 42, "iso_639_1": "en", "vote_average": 9.0 },
              { "file_path": "/good.jpg", "iso_639_1": 7, "vote_average": 1.0 }
            ] }
            """;
        Assert.Equal("/good.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
    }

    // NFO-13: a German server whose title was made in Japanese.
    private const string Languages = """
        {
          "posters": [
            { "file_path": "/textless.jpg", "iso_639_1": null, "vote_average": 9.0, "vote_count": 40 },
            { "file_path": "/japanese.jpg", "iso_639_1": "ja", "vote_average": 8.0, "vote_count": 30 },
            { "file_path": "/english.jpg", "iso_639_1": "en", "vote_average": 6.0, "vote_count": 20 },
            { "file_path": "/german.jpg", "iso_639_1": "de", "vote_average": 5.0, "vote_count": 2 }
          ],
          "backdrops": [
            { "file_path": "/german-bg.jpg", "iso_639_1": "de", "vote_average": 9.0, "vote_count": 40 },
            { "file_path": "/textless-bg.jpg", "iso_639_1": null, "vote_average": 5.0, "vote_count": 1 }
          ]
        }
        """;

    [Fact]
    public void Poster_prefers_the_titles_language_then_English_then_the_original_then_textless()
    {
        var root = Root(Languages);
        Assert.Equal("/german.jpg", ArtworkFetchService.PickBestImage(root, "posters", preferTitled: true, "de", "ja"));
        Assert.Equal("/english.jpg", ArtworkFetchService.PickBestImage(root, "posters", preferTitled: true, "fr", "ja"));

        var noEnglish = Root(Languages.Replace("\"en\"", "\"it\"", System.StringComparison.Ordinal));
        Assert.Equal("/japanese.jpg", ArtworkFetchService.PickBestImage(noEnglish, "posters", preferTitled: true, "fr", "ja"));
        Assert.Equal("/textless.jpg", ArtworkFetchService.PickBestImage(noEnglish, "posters", preferTitled: true, "fr", "ko"));
    }

    [Fact]
    public void Fanart_stays_textless_first_on_a_server_in_another_language()
    {
        Assert.Equal("/textless-bg.jpg", ArtworkFetchService.PickBestImage(Root(Languages), "backdrops", preferTitled: false, "de", "ja"));
        var noTextless = Root("""{ "backdrops": [ { "file_path": "/en-bg.jpg", "iso_639_1": "en", "vote_average": 9.0, "vote_count": 50 }, { "file_path": "/de-bg.jpg", "iso_639_1": "de", "vote_average": 4.0, "vote_count": 3 } ] }""");
        Assert.Equal("/de-bg.jpg", ArtworkFetchService.PickBestImage(noTextless, "backdrops", preferTitled: false, "de", null));
    }

    [Fact]
    public void Votes_count_by_how_many_there_are()
    {
        const string json = """
            { "posters": [
              { "file_path": "/one-vote.jpg", "iso_639_1": "en", "vote_average": 10.0, "vote_count": 1 },
              { "file_path": "/fifty-votes.jpg", "iso_639_1": "en", "vote_average": 6.0, "vote_count": 50 }
            ] }
            """;
        Assert.Equal("/fifty-votes.jpg", ArtworkFetchService.PickBestImage(Root(json), "posters", preferTitled: true));
    }

    [Theory]
    [InlineData("pt-BR", "pt")]
    [InlineData("DE", "de")]
    [InlineData("zh_TW", "zh")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Languages_are_compared_by_their_two_letters(string? language, string? expected)
    {
        Assert.Equal(expected, ItemLanguage.TwoLetter(language));
    }
}
