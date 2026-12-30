using System;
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
/// NFO-09: Overwrite mode compares before replacing, so an NFO that already
/// matches TMDB is not rewritten and does not count as enriched.
/// </summary>
public sealed class EnrichmentOverwriteTests : IDisposable
{
    private const string Details = """
        {
          "overview": "A plot.",
          "genres": [ { "name": "Drama" }, { "name": "Comedy" } ],
          "vote_average": 7.5,
          "production_companies": [ { "name": "Studio A" } ],
          "belongs_to_collection": { "name": "Saga" },
          "credits": { "cast": [ { "name": "Actor One", "character": "Hero" } ] }
        }
        """;

    private static readonly string[] Fields = ["plot", "genre", "rating", "studio", "set", "actor"];

    private readonly string _dir;
    private readonly string _nfo;
    private readonly Movie _movie;

    public EnrichmentOverwriteTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nfo-overwrite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _nfo = Path.Combine(_dir, "movie.nfo");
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
    public async Task An_nfo_that_already_matches_tmdb_is_left_alone()
    {
        // The same values, written the way another tool might: rating 7.50,
        // a collection with an overview, an actor with a thumbnail.
        WriteNfo("""
            <movie>
              <title>Film</title>
              <plot>A plot.</plot>
              <genre>Drama</genre>
              <genre>Comedy</genre>
              <rating>7.50</rating>
              <studio>Studio A</studio>
              <set><name>Saga</name><overview>Every film in it.</overview></set>
              <actor><name>Actor One</name><role>Hero</role><thumb>https://image.example.com/a.jpg</thumb></actor>
            </movie>
            """);
        var before = File.ReadAllBytes(_nfo);
        var writtenAt = File.GetLastWriteTimeUtc(_nfo);

        var (enriched, reason) = await Enrich();

        Assert.False(enriched, reason);
        Assert.Contains("already match TMDB", reason, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(_nfo));
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(_nfo));
    }

    [Fact]
    public async Task Only_a_real_difference_is_written()
    {
        WriteNfo("""
            <movie>
              <title>Film</title>
              <plot>An old plot.</plot>
              <genre>Drama</genre>
              <genre>Comedy</genre>
              <rating>7.5</rating>
              <studio>Studio A</studio>
              <set><name>Saga</name></set>
              <actor><name>Actor One</name><role>Hero</role><thumb>https://image.example.com/a.jpg</thumb></actor>
            </movie>
            """);

        var (enriched, _) = await Enrich();

        Assert.True(enriched);
        var root = XDocument.Load(_nfo).Root!;
        Assert.Equal("A plot.", root.Element("plot")!.Value);
        Assert.Equal(new[] { "Drama", "Comedy" }, root.Elements("genre").Select(e => e.Value));
        // The cast was the same, so it was kept as it was, thumbnail included.
        Assert.Equal("https://image.example.com/a.jpg", root.Element("actor")!.Element("thumb")!.Value);
    }

    [Fact]
    public async Task Different_genres_are_replaced()
    {
        WriteNfo("<movie><title>Film</title><plot>A plot.</plot><genre>Horror</genre></movie>");

        var (enriched, _) = await Enrich(["plot", "genre"]);

        Assert.True(enriched);
        Assert.Equal(new[] { "Drama", "Comedy" }, XDocument.Load(_nfo).Root!.Elements("genre").Select(e => e.Value));
    }

    [Fact]
    public async Task Gap_fill_still_fills_an_empty_field()
    {
        WriteNfo("<movie><title>Film</title><plot>My own plot.</plot></movie>");

        var (enriched, _) = await Enrich(["plot", "genre"], overwrite: false);

        Assert.True(enriched);
        var root = XDocument.Load(_nfo).Root!;
        Assert.Equal("My own plot.", root.Element("plot")!.Value);
        Assert.Equal(2, root.Elements("genre").Count());
    }

    private void WriteNfo(string xml) => File.WriteAllText(_nfo, xml);

    private async Task<(bool Enriched, string Reason)> Enrich(string[]? fields = null, bool overwrite = true)
    {
        using var client = new FakeTmdb(_ => FakeTmdb.Json(Details)).Client();
        return await TmdbEnrichmentService.TryEnrichAsync(
            Mock.Of<ILibraryManager>(), _movie, client, "key", fields ?? Fields, overwrite, CancellationToken.None);
    }
}
