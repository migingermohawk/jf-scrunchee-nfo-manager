using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO Manager finds a title's NFO the way Jellyfin 10.11 does, uses the
/// file that exists, and never creates a second one beside it.
/// </summary>
public sealed class NfoNamingTests : IDisposable
{
    private readonly string _root;

    public NfoNamingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-naming-" + Guid.NewGuid().ToString("N"));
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
    public void A_movie_nfo_named_after_the_video_is_found()
    {
        var (movie, dir) = Movie("Film (2020)");
        var nfo = Write(dir, "Film (2020).nfo");

        Assert.Equal(nfo, NfoService.ResolveExistingNfoPath(movie));
        // Jellyfin's own saver would still pick movie.nfo for a new one.
        Assert.Equal(Path.Combine(dir, "movie.nfo"), NfoService.ResolveNfoPath(movie));
    }

    [Fact]
    public void With_both_the_movie_nfo_wins_as_in_jellyfin()
    {
        var (movie, dir) = Movie("Film (2020)");
        Write(dir, "Film (2020).nfo");
        var movieNfo = Write(dir, "movie.nfo");

        Assert.Equal(movieNfo, NfoService.ResolveExistingNfoPath(movie));
    }

    [Fact]
    public void A_movie_in_a_shared_folder_only_uses_its_own_nfo()
    {
        var dir = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(dir);
        var movie = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Film (2020).mkv"), IsInMixedFolder = true };
        Write(dir, "movie.nfo");

        Assert.Null(NfoService.ResolveExistingNfoPath(movie));
        var own = Write(dir, "Film (2020).nfo");
        Assert.Equal(own, NfoService.ResolveExistingNfoPath(movie));
        Assert.Equal(new[] { own }, NfoService.NfoCandidates(movie));
    }

    [Fact]
    public void A_dvd_folder_uses_video_ts_then_movie_nfo_then_its_folder_name()
    {
        var dir = Path.Combine(_root, "Film (2000)");
        Directory.CreateDirectory(Path.Combine(dir, "VIDEO_TS"));
        var movie = new Movie { Id = Guid.NewGuid(), Path = dir, VideoType = VideoType.Dvd };

        Assert.Equal(
            new[] { Path.Combine(dir, "VIDEO_TS", "VIDEO_TS.nfo"), Path.Combine(dir, "movie.nfo"), Path.Combine(dir, "Film (2000).nfo") },
            NfoService.NfoCandidates(movie));
        var named = Write(dir, "Film (2000).nfo");
        Assert.Equal(named, NfoService.ResolveExistingNfoPath(movie));
        // The rip's pictures are in its own folder, not the one above it.
        Assert.Equal(dir, ImageResizeEngine.GetItemDirectory(movie));
    }

    [Fact]
    public void A_blu_ray_folder_uses_movie_nfo_then_its_folder_name()
    {
        var dir = Path.Combine(_root, "Film (2010)");
        Directory.CreateDirectory(dir);
        var movie = new Movie { Id = Guid.NewGuid(), Path = dir, VideoType = VideoType.BluRay };

        Assert.Equal(new[] { Path.Combine(dir, "movie.nfo"), Path.Combine(dir, "Film (2010).nfo") }, NfoService.NfoCandidates(movie));
    }

    [Fact]
    public void Shows_and_episodes_follow_jellyfin_too()
    {
        var show = Path.Combine(_root, "Show");
        var season = Path.Combine(show, "Season 01");
        Directory.CreateDirectory(season);

        Assert.Equal(new[] { Path.Combine(show, "tvshow.nfo") }, NfoService.NfoCandidates(new Series { Path = show }));
        Assert.Equal(
            new[] { Path.Combine(season, "Show S01E01.nfo") },
            NfoService.NfoCandidates(new Episode { Path = Path.Combine(season, "Show S01E01.mkv") }));
        Assert.Empty(NfoService.NfoCandidates(new Season { Path = season }));
    }

    [Fact]
    public void Tagging_changes_the_nfo_that_exists_and_creates_no_other()
    {
        var (movie, dir) = Movie("Film (2020)");
        var nfo = Write(dir, "Film (2020).nfo");

        Assert.True(NfoService.TrySyncTags(movie, ["Kids"], remove: false));

        Assert.Contains("<tag>Kids</tag>", File.ReadAllText(nfo), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir, "movie.nfo")));
        Assert.Equal(new[] { "Film (2020).nfo" }, Directory.GetFiles(dir).Select(Path.GetFileName));
    }

    [Fact]
    public void The_inspector_reads_and_writes_the_nfo_named_after_the_video()
    {
        var (movie, dir) = Movie("Film (2020)");
        var nfo = Write(dir, "Film (2020).nfo");

        Assert.Equal("<movie><title>Film (2020).nfo</title></movie>", NfoService.TryReadRaw(movie));
        Assert.Null(NfoService.TryWriteRaw(movie, "<movie><title>Edited</title></movie>"));
        Assert.Equal("<movie><title>Edited</title></movie>", File.ReadAllText(nfo));
        Assert.False(File.Exists(Path.Combine(dir, "movie.nfo")));
    }

    private (Movie Movie, string Dir) Movie(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return (new Movie { Id = Guid.NewGuid(), Name = name, Path = Path.Combine(dir, name + ".mkv") }, dir);
    }

    private static string Write(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, $"<movie><title>{name}</title></movie>");
        return path;
    }
}
