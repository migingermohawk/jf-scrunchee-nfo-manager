using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-13: enrichment asks TMDB in the title's metadata language, fills
/// text TMDB has no translation for from English, and takes the age rating
/// for the title's country (the US one when there is none).
/// </summary>
public sealed class LanguageTests : IDisposable
{
    private const string German = """
        {
          "overview": "Ein Plot.",
          "tagline": "",
          "release_dates": { "results": [
            { "iso_3166_1": "US", "release_dates": [ { "certification": "PG-13" } ] },
            { "iso_3166_1": "DE", "release_dates": [ { "certification": "" }, { "certification": "12" } ] }
          ] }
        }
        """;

    private const string English = """
        {
          "overview": "A plot.",
          "tagline": "A tagline.",
          "release_dates": { "results": [ { "iso_3166_1": "US", "release_dates": [ { "certification": "PG-13" } ] } ] }
        }
        """;

    private static readonly string[] Fields = ["plot", "tagline", "mpaa"];

    private readonly string _dir;
    private readonly string _nfo;
    private readonly Movie _movie;
    private readonly List<Uri> _requests = new();

    public LanguageTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nfo-language-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _nfo = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(_nfo, "<movie><title>Film</title></movie>");
        _movie = new Movie { Id = Guid.NewGuid(), Name = "Film", Path = Path.Combine(_dir, "Film.mkv") };
        _movie.SetProviderId(MetadataProvider.Tmdb, "603");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task A_german_title_gets_german_text_english_where_there_is_none_and_the_german_rating()
    {
        _movie.PreferredMetadataLanguage = "de";
        _movie.PreferredMetadataCountryCode = "DE";

        var (enriched, reason) = await Enrich();

        Assert.True(enriched, reason);
        var nfo = XDocument.Load(_nfo).Root!;
        Assert.Equal("Ein Plot.", nfo.Element("plot")!.Value);
        Assert.Equal("A tagline.", nfo.Element("tagline")!.Value);
        Assert.Equal("12", nfo.Element("mpaa")!.Value);
        Assert.Contains(_requests, u => u.Query.Contains("language=de", StringComparison.Ordinal));
        Assert.Contains(_requests, u => u.Query.Contains("language=en-US", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_country_with_no_rating_on_tmdb_gets_the_us_one()
    {
        _movie.PreferredMetadataLanguage = "de";
        _movie.PreferredMetadataCountryCode = "AT";

        await Enrich();

        Assert.Equal("PG-13", XDocument.Load(_nfo).Root!.Element("mpaa")!.Value);
    }

    [Fact]
    public async Task An_english_title_makes_one_request_with_no_language_fallback()
    {
        _movie.PreferredMetadataLanguage = "en";
        _movie.PreferredMetadataCountryCode = "GB";

        await Enrich();

        var request = Assert.Single(_requests);
        Assert.Contains("language=en", request.Query, StringComparison.Ordinal);
        Assert.Equal("PG-13", XDocument.Load(_nfo).Root!.Element("mpaa")!.Value);
    }

    private async Task<(bool Enriched, string Reason)> Enrich()
    {
        using var client = new FakeTmdb(uri =>
        {
            lock (_requests)
            {
                _requests.Add(uri);
            }

            return FakeTmdb.Json(uri.Query.Contains("language=de", StringComparison.Ordinal) ? German : English);
        }).Client();
        return await TmdbEnrichmentService.TryEnrichAsync(Mock.Of<ILibraryManager>(), _movie, client, "key", Fields, overwrite: false, CancellationToken.None);
    }
}
