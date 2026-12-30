using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-10: NFOs and pictures are written through a temporary file, so a
/// failure part-way never leaves a half-written NFO or a missing poster;
/// downloads are limited to .jpg/.jpeg/.png/.webp up to 30 MB.
/// </summary>
public sealed class SafeWriteTests : IDisposable
{
    private const string Images = """{ "posters": [ { "file_path": "/new.jpg", "iso_639_1": "en", "vote_average": 5 } ] }""";

    private const long ThirtyOneMegabytes = 31L * 1024 * 1024;

    private readonly string _dir;
    private readonly byte[] _oldPoster = Enumerable.Repeat((byte)7, 5000).ToArray();

    public SafeWriteTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nfo-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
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
    public void A_write_replaces_the_file_and_leaves_nothing_behind()
    {
        var path = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(path, "<movie>old</movie>");

        SafeFileWriter.Replace(path, temp => File.WriteAllText(temp, "<movie>new</movie>"));

        Assert.Equal("<movie>new</movie>", File.ReadAllText(path));
        Assert.Equal(new[] { "movie.nfo" }, Names());
    }

    [Fact]
    public void A_write_that_fails_part_way_leaves_the_old_file_as_it_was()
    {
        var path = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(path, "<movie><title>Film</title><plot>A long plot.</plot></movie>");
        var before = File.ReadAllBytes(path);

        Assert.Throws<IOException>(() => SafeFileWriter.Replace(path, temp =>
        {
            File.WriteAllText(temp, "<movie><tit");
            throw new IOException("No space left on device");
        }));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(new[] { "movie.nfo" }, Names());
    }

    [Fact]
    public void The_new_file_keeps_the_old_permissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(path, "old");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(path, mode);

        SafeFileWriter.Replace(path, temp => File.WriteAllText(temp, "new"));

        Assert.Equal(mode, File.GetUnixFileMode(path));
    }

    [Fact]
    public void A_folder_that_takes_no_new_files_is_written_in_place_as_before()
    {
        // Root ignores folder permissions, so this only means something as a normal user.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var path = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(path, "old");
        var folderMode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            SafeFileWriter.Replace(path, temp => File.WriteAllText(temp, "new"));
        }
        finally
        {
            File.SetUnixFileMode(_dir, folderMode);
        }

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal(new[] { "movie.nfo" }, Names());
    }

    [Fact]
    public void Tag_and_inspector_writes_go_through_a_temporary_file()
    {
        var movie = Movie();
        var nfo = Path.Combine(_dir, "movie.nfo");
        File.WriteAllText(nfo, "<movie><title>Film</title></movie>");

        Assert.True(NfoService.TrySyncTags(movie, ["Kids"], remove: false));
        Assert.Contains("<tag>Kids</tag>", File.ReadAllText(nfo), StringComparison.Ordinal);
        Assert.Null(NfoService.TryWriteRaw(movie, "<movie><title>Edited</title></movie>"));
        Assert.Equal("<movie><title>Edited</title></movie>", File.ReadAllText(nfo));
        Assert.Equal(new[] { "movie.nfo" }, Names());
    }

    [Fact]
    public async Task A_new_poster_replaces_the_old_one_in_another_format()
    {
        var newPoster = Enumerable.Repeat((byte)9, 8000).ToArray();
        var (changed, _, written) = await Fetch(uri => IsImageRequest(uri) ? FakeTmdb.Bytes(newPoster) : FakeTmdb.Json(Images));

        Assert.True(changed);
        Assert.Equal(new[] { Path.Combine(_dir, "poster.jpg") }, written);
        Assert.Equal(newPoster, File.ReadAllBytes(Path.Combine(_dir, "poster.jpg")));
        // The old poster.png goes only once the new one is in place.
        Assert.Equal(new[] { "movie.nfo", "poster.jpg" }, Names());
    }

    [Fact]
    public async Task A_download_that_breaks_off_keeps_the_old_poster()
    {
        var (changed, _, _) = await Fetch(uri => IsImageRequest(uri) ? FakeTmdb.Stream(new BreakingStream(3000)) : FakeTmdb.Json(Images));

        Assert.False(changed);
        AssertOldPosterKept();
    }

    [Fact]
    public void Downloads_are_capped_at_30_MB()
    {
        Assert.Equal(30L * 1024 * 1024, ArtworkFetchService.MaxDownloadBytes);
    }

    [Fact]
    public async Task A_picture_larger_than_30_MB_is_not_downloaded()
    {
        var (changed, _, _) = await Fetch(uri =>
        {
            if (!IsImageRequest(uri))
            {
                return FakeTmdb.Json(Images);
            }

            var response = FakeTmdb.Bytes(new byte[10]);
            response.Content.Headers.ContentLength = ThirtyOneMegabytes;
            return response;
        });

        Assert.False(changed);
        AssertOldPosterKept();
    }

    [Fact]
    public async Task A_picture_that_turns_out_larger_than_30_MB_is_dropped()
    {
        var (changed, _, _) = await Fetch(uri => IsImageRequest(uri)
            ? FakeTmdb.Stream(new LongStream(ThirtyOneMegabytes))
            : FakeTmdb.Json(Images));

        Assert.False(changed);
        AssertOldPosterKept();
    }

    [Fact]
    public async Task Only_jpg_png_and_webp_pictures_are_downloaded()
    {
        var requests = new List<Uri>();
        var (changed, _, _) = await Fetch(
            uri =>
            {
                requests.Add(uri);
                return IsImageRequest(uri)
                    ? FakeTmdb.Bytes(new byte[100])
                    : FakeTmdb.Json("""{ "posters": [ { "file_path": "/logo.svg", "iso_639_1": "en" } ] }""");
            });

        Assert.False(changed);
        Assert.DoesNotContain(requests, IsImageRequest);
        AssertOldPosterKept();
    }

    [Fact]
    public async Task A_write_that_fails_keeps_the_old_poster()
    {
        // Something in the way of poster.jpg: the final step fails.
        Directory.CreateDirectory(Path.Combine(_dir, "poster.jpg"));

        var (changed, _, _) = await Fetch(uri => IsImageRequest(uri) ? FakeTmdb.Bytes(new byte[100]) : FakeTmdb.Json(Images));

        Assert.False(changed);
        Assert.Equal(_oldPoster, File.ReadAllBytes(Path.Combine(_dir, "poster.png")));
        Assert.Equal(new[] { "movie.nfo", "poster.jpg", "poster.png" }, Names());
        Assert.True(Directory.Exists(Path.Combine(_dir, "poster.jpg")));
    }

    private static bool IsImageRequest(Uri uri) => uri.Host == "image.tmdb.org";

    private async Task<(bool Changed, string Reason, List<string> Written)> Fetch(Func<Uri, System.Net.Http.HttpResponseMessage> respond)
    {
        File.WriteAllText(Path.Combine(_dir, "movie.nfo"), "<movie><title>Film</title></movie>");
        File.WriteAllBytes(Path.Combine(_dir, "poster.png"), _oldPoster);
        using var client = new FakeTmdb(respond).Client();
        return await ArtworkFetchService.TryFetchAsync(Movie(), client, "key", ["poster"], CancellationToken.None);
    }

    private void AssertOldPosterKept()
    {
        Assert.Equal(_oldPoster, File.ReadAllBytes(Path.Combine(_dir, "poster.png")));
        Assert.Equal(new[] { "movie.nfo", "poster.png" }, Names());
    }

    private Movie Movie()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film", Path = Path.Combine(_dir, "Film.mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, "603");
        return movie;
    }

    private string[] Names() =>
        Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;
}
