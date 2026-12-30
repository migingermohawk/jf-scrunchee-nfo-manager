using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-05: a TMDB timeout or a body that isn't JSON is "lookup failed" for
/// that one title; the run carries on.
/// </summary>
public sealed class TmdbLookupTests : IDisposable
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(300);

    private readonly string _root;

    public TmdbLookupTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-tmdb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task A_timeout_is_a_failed_lookup()
    {
        using var client = new FakeTmdb((_, ct) => FakeTmdb.Hang(ct)).Client(ShortTimeout);
        Assert.Null(await TmdbHttp.GetJsonObjectAsync(client, "https://api.example.com/x", CancellationToken.None));
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("[1, 2, 3]")]
    [InlineData("")]
    public async Task A_body_that_is_not_a_json_object_is_a_failed_lookup(string body)
    {
        using var client = new FakeTmdb(_ => FakeTmdb.Json(body)).Client();
        Assert.Null(await TmdbHttp.GetJsonObjectAsync(client, "https://api.example.com/x", CancellationToken.None));
    }

    [Fact]
    public async Task An_error_status_is_a_failed_lookup()
    {
        using var client = new FakeTmdb(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)).Client();
        Assert.Null(await TmdbHttp.GetJsonObjectAsync(client, "https://api.example.com/x", CancellationToken.None));
    }

    [Fact]
    public async Task Stopping_the_run_still_stops_it()
    {
        using var client = new FakeTmdb((_, ct) => FakeTmdb.Hang(ct)).Client(Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => TmdbHttp.GetJsonObjectAsync(client, "https://api.example.com/x", cts.Token));
    }

    [Fact]
    public async Task One_slow_title_does_not_stop_an_enrichment_run()
    {
        var movies = new[] { Movie("Slow Film", "1"), Movie("Quick Film", "2") };
        var folder = new Folder { Id = Guid.NewGuid(), Path = _root };
        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.FindByPath(It.IsAny<string>(), It.IsAny<bool?>())).Returns(folder);
        libraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(movies.Cast<BaseItem>().ToList());

        using var client = new FakeTmdb((uri, ct) => uri.AbsolutePath.EndsWith("/movie/1", StringComparison.Ordinal)
            ? FakeTmdb.Hang(ct)
            : Task.FromResult(FakeTmdb.Json("""{ "overview": "A plot from TMDB." }"""))).Client(ShortTimeout);

        var (scanned, enriched, _) = await EnrichmentEngine.RunAsync(
            libraryManager.Object, client, _root, "key", ["plot"], overwrite: false, CancellationToken.None);

        Assert.Equal(2, scanned);
        Assert.Equal(1, enriched);
        Assert.Contains("A plot from TMDB.", File.ReadAllText(NfoOf("Quick Film")), StringComparison.Ordinal);
        Assert.DoesNotContain("<plot>", File.ReadAllText(NfoOf("Slow Film")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_timeout_while_enriching_one_title_is_reported_not_thrown()
    {
        var movie = Movie("Slow Film", "1");
        using var client = new FakeTmdb((_, ct) => FakeTmdb.Hang(ct)).Client(ShortTimeout);

        var (enriched, reason) = await TmdbEnrichmentService.TryEnrichAsync(
            Mock.Of<ILibraryManager>(), movie, client, "key", ["plot"], false, CancellationToken.None);

        Assert.False(enriched);
        Assert.Contains("lookup failed", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bad_json_from_the_images_lookup_is_reported_not_thrown()
    {
        var movie = Movie("Film", "1");
        using var client = new FakeTmdb(_ => FakeTmdb.Json("{ not json")).Client();

        var (changed, reason, written) = await ArtworkFetchService.TryFetchAsync(
            movie, client, "key", ["poster"], CancellationToken.None);

        Assert.False(changed);
        Assert.Empty(written);
        Assert.Contains("lookup failed", reason, StringComparison.Ordinal);
    }

    private Movie Movie(string name, string tmdbId)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "movie.nfo"), $"<movie><title>{name}</title><uniqueid type=\"tmdb\">{tmdbId}</uniqueid></movie>");
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, Path = Path.Combine(dir, name + ".mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, tmdbId);
        return movie;
    }

    private string NfoOf(string name) => Path.Combine(_root, name, "movie.nfo");
}
