using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Api;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-01: an artwork run touches only movies, shows, seasons and episodes,
/// and never a home videos and photos library, even when its mapping sits
/// on a folder above every library.
/// </summary>
public sealed class ArtworkScopeTests : IDisposable
{
    private const long TargetBytes = 100 * 1024;
    private const int BigFileBytes = 300 * 1024;
    private const int EncodedBytes = 10 * 1024;

    private readonly string _root;
    private readonly string _media;
    private readonly string _moviesLocation;
    private readonly string _tvLocation;
    private readonly string _photosLocation;
    private readonly List<BaseItem> _items = new();
    private readonly List<VirtualFolderInfo> _libraries;
    private readonly List<string> _encoderInputs = new();

    private readonly Movie _movie;
    private readonly Photo _photo;
    private readonly Video _homeVideo;
    private readonly string _moviePoster;
    private readonly string _showPoster;
    private readonly string[] _photoFiles;

    public ArtworkScopeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-artwork-scope-" + Guid.NewGuid().ToString("N"));
        _media = Path.Combine(_root, "media");
        _moviesLocation = Path.Combine(_media, "Movies");
        _tvLocation = Path.Combine(_media, "TV");
        _photosLocation = Path.Combine(_media, "Photos");

        var movieDir = Dir(_moviesLocation, "Film (2020)");
        var showDir = Dir(_tvLocation, "Show");
        var seasonDir = Dir(showDir, "Season 01");
        var albumDir = Dir(_photosLocation, "Holiday");

        _moviePoster = BigFile(movieDir, "poster.jpg");
        _showPoster = BigFile(showDir, "poster.jpg");
        _photoFiles =
        [
            BigFile(albumDir, "beach.jpg"),
            BigFile(albumDir, "sunset.png"),
            BigFile(albumDir, "pier.webp"),
            BigFile(_photosLocation, "cover.jpg"),
        ];

        Add(new Folder { Path = _moviesLocation });
        Add(new Folder { Path = _tvLocation });
        Add(new Folder { Path = _photosLocation });
        _movie = Add(new Movie { Path = Path.Combine(movieDir, "Film (2020).mkv") });
        Add(new Series { Path = showDir });
        Add(new Season { Path = seasonDir });
        Add(new Episode { Path = Path.Combine(seasonDir, "Show S01E01.mkv") });
        Add(new PhotoAlbum { Path = albumDir });
        _photo = Add(new Photo { Path = _photoFiles[0] });
        Add(new Photo { Path = _photoFiles[1] });
        Add(new Photo { Path = _photoFiles[2] });
        _homeVideo = Add(new Video { Path = Path.Combine(albumDir, "clip.mp4") });

        _libraries =
        [
            Library("Movies", CollectionTypeOptions.movies, _moviesLocation),
            Library("TV", CollectionTypeOptions.tvshows, _tvLocation),
            Library("Family", CollectionTypeOptions.homevideos, _photosLocation),
        ];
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
    public void Only_movies_shows_seasons_and_episodes_are_artwork_items()
    {
        var none = Array.Empty<string>();
        Assert.True(ImageResizeEngine.IsArtworkItem(new Movie { Path = "/m/Film/Film.mkv" }, none));
        Assert.True(ImageResizeEngine.IsArtworkItem(new Series { Path = "/t/Show" }, none));
        Assert.True(ImageResizeEngine.IsArtworkItem(new Season { Path = "/t/Show/Season 01" }, none));
        Assert.True(ImageResizeEngine.IsArtworkItem(new Episode { Path = "/t/Show/Season 01/e.mkv" }, none));

        Assert.False(ImageResizeEngine.IsArtworkItem(new Photo { Path = "/p/a/b.jpg" }, none));
        Assert.False(ImageResizeEngine.IsArtworkItem(new PhotoAlbum { Path = "/p/a" }, none));
        Assert.False(ImageResizeEngine.IsArtworkItem(new Video { Path = "/p/a/clip.mp4" }, none));
        Assert.False(ImageResizeEngine.IsArtworkItem(new Folder { Path = "/m" }, none));
        Assert.False(ImageResizeEngine.IsArtworkItem(new MusicAlbum { Path = "/music/Album" }, none));
        Assert.False(ImageResizeEngine.IsArtworkItem(new Movie(), none));
    }

    [Fact]
    public void Nothing_inside_a_home_videos_and_photos_library_is_an_artwork_item()
    {
        var skipped = ImageResizeEngine.GetSkippedLocations(_libraries);

        Assert.Equal(new[] { _photosLocation }, skipped);
        // Even a movie-shaped item, should one ever turn up there.
        Assert.False(ImageResizeEngine.IsArtworkItem(new Movie { Path = Path.Combine(_photosLocation, "x", "x.mkv") }, skipped));
        Assert.True(ImageResizeEngine.IsArtworkItem(_movie, skipped));
    }

    [Fact]
    public async Task A_mapping_above_every_library_leaves_the_photos_alone()
    {
        var photosBefore = _photoFiles.Select(File.ReadAllBytes).ToList();

        var (scanned, pulled, resized, saved, _) = await ImageResizeEngine.RunAsync(
            LibraryManager(), Encoder(), _media, TargetBytes, TargetBytes, null, null, null, CancellationToken.None);

        // The movie, the show, its season and its episode.
        Assert.Equal(4, scanned);
        Assert.Equal(0, pulled);
        Assert.Equal(2, resized);
        Assert.Equal(2L * (BigFileBytes - EncodedBytes), saved);
        Assert.Equal(EncodedBytes, new FileInfo(_moviePoster).Length);
        Assert.Equal(EncodedBytes, new FileInfo(_showPoster).Length);

        for (var i = 0; i < _photoFiles.Length; i++)
        {
            Assert.Equal(photosBefore[i], File.ReadAllBytes(_photoFiles[i]));
        }

        Assert.DoesNotContain(_encoderInputs, p => LibraryPaths.IsUnder(p, _photosLocation));
    }

    [Fact]
    public async Task A_mapping_on_the_photos_library_itself_changes_nothing()
    {
        var photosBefore = _photoFiles.Select(File.ReadAllBytes).ToList();

        var (scanned, _, resized, _, _) = await ImageResizeEngine.RunAsync(
            LibraryManager(), Encoder(), _photosLocation, TargetBytes, TargetBytes, null, null, null, CancellationToken.None);

        Assert.Equal(0, scanned);
        Assert.Equal(0, resized);
        Assert.Empty(_encoderInputs);
        for (var i = 0; i < _photoFiles.Length; i++)
        {
            Assert.Equal(photosBefore[i], File.ReadAllBytes(_photoFiles[i]));
        }
    }

    [Fact]
    public async Task A_newly_added_photo_or_home_video_is_not_resized()
    {
        var libraryManager = LibraryManager();
        var encoder = Encoder();

        foreach (BaseItem item in new BaseItem[] { _photo, _homeVideo })
        {
            var result = await ImageResizeEngine.RunSingleItemAsync(
                libraryManager, encoder, item, TargetBytes, TargetBytes, null, null, null, CancellationToken.None);
            Assert.Equal((0, 0, 0L), result);
        }

        Assert.Empty(_encoderInputs);
        Assert.Equal(BigFileBytes, new FileInfo(_photoFiles[0]).Length);

        // A newly added movie still is.
        var (_, resized, _) = await ImageResizeEngine.RunSingleItemAsync(
            libraryManager, encoder, _movie, TargetBytes, TargetBytes, null, null, null, CancellationToken.None);
        Assert.Equal(1, resized);
    }

    [Fact]
    public void Libraries_covering_a_folder()
    {
        Assert.Equal(
            new[] { "Movies", "TV", "Family" },
            LibraryPaths.LibrariesCovering(_media, _libraries).Select(l => l.Name));
        Assert.Equal(
            new[] { "Movies" },
            LibraryPaths.LibrariesCovering(Path.Combine(_moviesLocation, "Film (2020)"), _libraries).Select(l => l.Name));
        Assert.Empty(LibraryPaths.LibrariesCovering(Path.Combine(_root, "elsewhere"), _libraries));
    }

    [Fact]
    public void The_picker_lists_the_libraries_a_folder_covers()
    {
        var result = Controller().Browse(_media).Value;

        Assert.NotNull(result);
        Assert.Equal(
            new[] { ("Movies", false), ("TV", false), ("Family", true) },
            result!.Libraries.Select(l => (l.Name, l.ArtworkSkipped)));
    }

    [Fact]
    public async Task Resizing_one_folder_in_a_photos_library_is_refused()
    {
        var album = Path.Combine(_photosLocation, "Holiday");
        var response = await Controller().ResizeOne(
            new AdminController.ResizeOneRequest(album, null, 100), CancellationToken.None);

        var refused = Assert.IsType<BadRequestObjectResult>(response.Result);
        Assert.Contains("home videos and photos", refused.Value as string, StringComparison.Ordinal);
        Assert.Empty(_encoderInputs);
        Assert.Equal(BigFileBytes, new FileInfo(_photoFiles[0]).Length);
    }

    [Fact]
    public async Task Resizing_one_title_uses_both_targets_and_lists_each_picture()
    {
        // Both 300 KB: the poster is over its 100 KB target, the fanart under its 400 KB one.
        var movieDir = Path.GetDirectoryName(_moviePoster)!;
        var fanart = BigFile(movieDir, "fanart.jpg");

        var response = await Controller().ResizeOne(
            new AdminController.ResizeOneRequest(movieDir, null, 100, 400), CancellationToken.None);

        var result = Assert.IsType<AdminController.ResizeOneResponse>(response.Value);
        Assert.Equal(1, result.ImagesResized);
        Assert.Equal(EncodedBytes, new FileInfo(_moviePoster).Length);
        Assert.Equal(BigFileBytes, new FileInfo(fanart).Length);
        Assert.Equal(2, result.Lines.Count);
        Assert.Contains(result.Lines, l => l.StartsWith("poster.jpg: Resized from", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.StartsWith("fanart.jpg: Already", StringComparison.Ordinal) && l.Contains("400KB target", StringComparison.Ordinal));
    }

    private static string Dir(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string BigFile(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        var bytes = new byte[BigFileBytes];
        new Random(name.GetHashCode(StringComparison.Ordinal)).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static VirtualFolderInfo Library(string name, CollectionTypeOptions type, string location) =>
        new() { Name = name, CollectionType = type, Locations = [location] };

    private T Add<T>(T item)
        where T : BaseItem
    {
        item.Id = Guid.NewGuid();
        _items.Add(item);
        return item;
    }

    private ILibraryManager LibraryManager()
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(() => _libraries);
        // Only the library folders resolve; a plain folder above them (the
        // shared parent) does not, as on a real server.
        mock.Setup(m => m.FindByPath(It.IsAny<string>(), It.IsAny<bool?>()))
            .Returns((string path, bool? _) => _items.FirstOrDefault(i => i is Folder && SamePath(i.Path, path)));
        mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                // Setting Parent only stores its id.
                var parent = _items.Single(i => i.Id == q.ParentId);
                return _items.Where(i => i.Id != parent.Id && LibraryPaths.IsUnder(i.Path, parent.Path)).ToList();
            });
        return mock.Object;
    }

    private IImageEncoder Encoder()
    {
        var mock = new Mock<IImageEncoder>();
        // Pictures named fanart are wide; everything else is a tall poster.
        mock.Setup(m => m.GetImageSize(It.IsAny<string>()))
            .Returns((string path) =>
            {
                _encoderInputs.Add(path);
                return Path.GetFileName(path).StartsWith("fanart", StringComparison.Ordinal)
                    ? new ImageDimensions(3840, 2160)
                    : new ImageDimensions(2000, 3000);
            });
        mock.Setup(m => m.EncodeImage(
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<ImageOrientation?>(),
                It.IsAny<int>(),
                It.IsAny<ImageProcessingOptions>(),
                It.IsAny<ImageFormat>()))
            .Returns((string input, DateTime _, string output, bool _, ImageOrientation? _, int _, ImageProcessingOptions _, ImageFormat _) =>
            {
                _encoderInputs.Add(input);
                File.WriteAllBytes(output, new byte[EncodedBytes]);
                return output;
            });
        return mock.Object;
    }

    private AdminController Controller() => new(
        LibraryManager(),
        Mock.Of<ITaskManager>(),
        Mock.Of<IHttpClientFactory>(),
        Encoder(),
        NullLogger<AdminController>.Instance);

    private static bool SamePath(string? a, string b) =>
        a is not null && string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);
}
