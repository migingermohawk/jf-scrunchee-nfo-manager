using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-16: scheduled runs skip titles that haven't changed since they were
/// last done, so a library isn't looked up on TMDB again on every run.
/// Every title is done again after 30 days; Run now never skips.
/// </summary>
public sealed class RunMemoryTests : IDisposable
{
    private const int Titles = 3;

    private readonly string _root;
    private readonly string _movies;
    private readonly Folder _library;
    private readonly List<Movie> _items = new();
    private readonly List<Uri> _requests = new();
    private readonly DateTime _now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    public RunMemoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-memory-" + Guid.NewGuid().ToString("N"));
        _movies = Path.Combine(_root, "Movies");
        _library = new Folder { Id = Guid.NewGuid(), Path = _movies };
        for (var n = 1; n <= Titles; n++)
        {
            var dir = Path.Combine(_movies, $"Film {n} (2020)");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "movie.nfo"), $"<movie><title>Film {n}</title></movie>");
            var movie = new Movie { Id = Guid.NewGuid(), Name = $"Film {n}", Path = Path.Combine(dir, $"Film {n} (2020).mkv") };
            movie.SetProviderId(MetadataProvider.Tmdb, (600 + n).ToString(System.Globalization.CultureInfo.InvariantCulture));
            _items.Add(movie);
        }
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
    public void A_title_counts_as_done_only_with_the_same_fields_the_same_nfo_and_for_30_days()
    {
        var memory = new RunMemory(Path.Combine(_root, "memory.json"));
        var id = Guid.NewGuid();
        var nfoTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var signature = RunMemory.EnrichmentSignature(["plot", "genre"], overwrite: true);
        memory.Remember(RunMemory.Enrichment, id, signature, nfoTime, null, _now);

        Assert.True(memory.IsDone(RunMemory.Enrichment, id, RunMemory.EnrichmentSignature(["genre", "plot"], true), nfoTime, _now.AddDays(29)));
        Assert.False(memory.IsDone(RunMemory.Enrichment, id, RunMemory.EnrichmentSignature(["plot", "genre"], false), nfoTime, _now));
        Assert.False(memory.IsDone(RunMemory.Enrichment, id, signature, nfoTime.AddSeconds(1), _now));
        Assert.False(memory.IsDone(RunMemory.Enrichment, id, signature, nfoTime, _now.AddDays(30)));
        Assert.False(memory.IsDone(RunMemory.Artwork, id, signature, nfoTime, _now));
        Assert.False(memory.IsDone(RunMemory.Enrichment, Guid.NewGuid(), signature, nfoTime, _now));
    }

    [Fact]
    public void A_fetch_counts_as_done_only_while_its_files_are_there()
    {
        var memory = new RunMemory(Path.Combine(_root, "memory.json"));
        var id = Guid.NewGuid();
        var poster = Path.Combine(_root, "poster.jpg");
        File.WriteAllBytes(poster, [1, 2, 3]);
        memory.Remember(RunMemory.Artwork, id, RunMemory.ArtworkSignature(["poster"]), null, [poster], _now);

        Assert.True(memory.IsDone(RunMemory.Artwork, id, RunMemory.ArtworkSignature(["poster"]), null, _now));
        File.Delete(poster);
        Assert.False(memory.IsDone(RunMemory.Artwork, id, RunMemory.ArtworkSignature(["poster"]), null, _now));
    }

    [Fact]
    public void It_is_kept_across_restarts_without_titles_done_over_30_days_ago()
    {
        var path = Path.Combine(_root, "memory.json");
        var recent = Guid.NewGuid();
        var old = Guid.NewGuid();
        var first = new RunMemory(path);
        first.Remember(RunMemory.Enrichment, recent, "plot|fill", null, null, _now);
        first.Remember(RunMemory.Enrichment, old, "plot|fill", null, null, _now.AddDays(-31));
        first.Save(_now);

        var again = new RunMemory(path);
        Assert.True(again.IsDone(RunMemory.Enrichment, recent, "plot|fill", null, _now));
        Assert.DoesNotContain(old.ToString("N"), File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_file_only_means_titles_are_done_again()
    {
        var path = Path.Combine(_root, "memory.json");
        File.WriteAllText(path, "{ not json");

        var memory = new RunMemory(path);

        Assert.False(memory.IsDone(RunMemory.Enrichment, Guid.NewGuid(), "plot|fill", null, _now));
        memory.Remember(RunMemory.Enrichment, Guid.NewGuid(), "plot|fill", null, null, _now);
        memory.Save(_now);
        Assert.StartsWith("{\"enrich:", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scheduled_enrichment_run_looks_up_only_the_titles_that_changed()
    {
        var memory = new RunMemory(Path.Combine(_root, "memory.json"));

        var first = await Enrich(memory, skipUnchanged: true);
        Assert.Equal((Titles, Titles, 0), first);
        Assert.Equal(Titles, TakeRequests());

        var second = await Enrich(memory, skipUnchanged: true);
        Assert.Equal((Titles, 0, Titles), second);
        Assert.Equal(0, TakeRequests());

        // Someone edits one title's NFO: only that one is looked up again.
        var edited = NfoOf(_items[1]);
        File.SetLastWriteTimeUtc(edited, File.GetLastWriteTimeUtc(edited).AddMinutes(5));
        var third = await Enrich(memory, skipUnchanged: true);
        Assert.Equal(Titles - 1, third.Skipped);
        Assert.Equal(1, TakeRequests());

        // Run now does every title.
        var runNow = await Enrich(memory, skipUnchanged: false);
        Assert.Equal(0, runNow.Skipped);
        Assert.Equal(Titles, TakeRequests());
    }

    [Fact]
    public async Task A_scheduled_artwork_run_fetches_again_only_where_the_files_are_gone()
    {
        var memory = new RunMemory(Path.Combine(_root, "memory.json"));

        var first = await FetchArtwork(memory, skipUnchanged: true);
        Assert.Equal(Titles, first.Pulled);
        Assert.True(TakeRequests() >= Titles);
        Assert.All(_items, m => Assert.True(File.Exists(PosterOf(m))));

        var second = await FetchArtwork(memory, skipUnchanged: true);
        Assert.Equal((0, Titles), (second.Pulled, second.Skipped));
        Assert.Equal(0, TakeRequests());

        File.Delete(PosterOf(_items[0]));
        var third = await FetchArtwork(memory, skipUnchanged: true);
        Assert.Equal((1, Titles - 1), (third.Pulled, third.Skipped));
        Assert.True(File.Exists(PosterOf(_items[0])));
    }

    private static string NfoOf(Movie movie) => Path.Combine(Path.GetDirectoryName(movie.Path)!, "movie.nfo");

    private static string PosterOf(Movie movie) => Path.Combine(Path.GetDirectoryName(movie.Path)!, "poster.jpg");

    private int TakeRequests()
    {
        lock (_requests)
        {
            var count = _requests.Count;
            _requests.Clear();
            return count;
        }
    }

    private async Task<(int Scanned, int Enriched, int Skipped)> Enrich(RunMemory memory, bool skipUnchanged)
    {
        using var client = Tmdb().Client();
        return await EnrichmentEngine.RunAsync(
            Library().Object, client, _movies, "key", ["plot"], overwrite: true, CancellationToken.None, null, null, memory, skipUnchanged);
    }

    private async Task<(int Pulled, int Skipped)> FetchArtwork(RunMemory memory, bool skipUnchanged)
    {
        using var client = Tmdb().Client();
        var (_, pulled, _, _, skipped) = await ImageResizeEngine.RunAsync(
            Library().Object, Mock.Of<IImageEncoder>(), _movies, 100 * 1024, 300 * 1024, client, "key", ["poster"], CancellationToken.None, null, null, memory, skipUnchanged);
        return (pulled, skipped);
    }

    private FakeTmdb Tmdb() => new(uri =>
    {
        lock (_requests)
        {
            _requests.Add(uri);
        }

        if (uri.Host == "image.tmdb.org")
        {
            return FakeTmdb.Bytes(new byte[1024]);
        }

        return FakeTmdb.Json(uri.AbsolutePath.EndsWith("/images", StringComparison.Ordinal)
            ? """{ "posters": [ { "file_path": "/poster.jpg", "iso_639_1": "en", "vote_average": 5.0, "vote_count": 3 } ] }"""
            : $$"""{ "overview": "A plot written at {{Guid.NewGuid():N}}.", "original_language": "en" }""");
    });

    private Mock<ILibraryManager> Library()
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(
            [new VirtualFolderInfo { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_movies] }]);
        mock.Setup(m => m.FindByPath(_movies, true)).Returns(_library);
        mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => _items.Cast<BaseItem>().ToList());
        return mock;
    }
}
