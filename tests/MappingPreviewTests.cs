using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// Preview: what a mapping would change, read from the library and the
/// files without writing anything.
/// </summary>
public sealed class MappingPreviewTests : IDisposable
{
    private readonly string _root;
    private readonly string _movies;
    private readonly string _photos;
    private readonly List<BaseItem> _items = new();

    public MappingPreviewTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-preview-" + Guid.NewGuid().ToString("N"));
        _movies = Path.Combine(_root, "Movies");
        _photos = Path.Combine(_root, "Photos");
        Directory.CreateDirectory(_movies);
        Directory.CreateDirectory(_photos);
        _items.Add(new Folder { Id = Guid.NewGuid(), Path = _movies });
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
    public void Tags_lists_the_titles_that_would_get_them()
    {
        Movie("Klaus", 2019, tags: ["Christmas"]);
        Movie("Hilda", 2018);
        Movie("Bluey", 2018);

        var add = MappingPreview.ForTags(LibraryManager(), new FolderTagMapping { FolderPath = _movies, TagNames = ["Christmas"] });
        var remove = MappingPreview.ForTags(LibraryManager(), new FolderTagMapping { FolderPath = _movies, TagNames = ["Christmas"], Action = "Remove" });

        Assert.Equal("Would tag 2 of 3 titles.", add.Summary);
        Assert.Equal(new[] { "Hilda (2018)", "Bluey (2018)" }, add.Lines);
        Assert.Equal("Would take the tags off 1 of 3 titles.", remove.Summary);
        Assert.Equal(new[] { "Klaus (2019)" }, remove.Lines);
    }

    [Fact]
    public void Enrichment_lists_the_empty_fields_and_the_titles_without_an_nfo()
    {
        Movie("Klaus", 2019, nfo: "<movie><title>Klaus</title><plot>A postman.</plot></movie>");
        Movie("Hilda", 2018, nfo: "<movie><title>Hilda</title></movie>");
        Movie("Bluey", 2018);

        var gapFill = MappingPreview.ForEnrichment(LibraryManager(), new FolderEnrichmentMapping { FolderPath = _movies, Fields = ["plot", "genre"] });
        var overwrite = MappingPreview.ForEnrichment(LibraryManager(), new FolderEnrichmentMapping { FolderPath = _movies, Fields = ["plot"], Overwrite = true });

        Assert.Equal("2 of 2 titles: empty fields to fill from TMDB.", gapFill.Summary);
        Assert.Equal(new[] { "Klaus (2019): genres", "Hilda (2018): plot, genres", "1 title has no NFO file and is skipped." }, gapFill.Lines);
        Assert.Equal("Would compare 2 titles with TMDB and change only what differs.", overwrite.Summary);
    }

    [Fact]
    public void Artwork_lists_pictures_over_their_target_and_the_skipped_libraries()
    {
        var dir = Movie("Klaus", 2019);
        File.WriteAllBytes(Path.Combine(dir, "poster.jpg"), new byte[200 * 1024]);
        File.WriteAllBytes(Path.Combine(dir, "fanart.jpg"), new byte[200 * 1024]);
        File.WriteAllBytes(Path.Combine(_photos, "beach.jpg"), new byte[900 * 1024]);
        var encoder = new Mock<IImageEncoder>();
        encoder.Setup(e => e.GetImageSize(It.IsAny<string>()))
            .Returns((string path) => path.EndsWith("poster.jpg", StringComparison.Ordinal) ? new ImageDimensions(2000, 3000) : new ImageDimensions(3840, 2160));

        var (summary, lines) = MappingPreview.ForArtwork(
            LibraryManager(),
            encoder.Object,
            new FolderImageResizeMapping { FolderPath = _root, TargetSizeKb = 100, FanartTargetSizeKb = 300, ArtworkFields = ["poster"] });

        // The fanart is under its own 300 KB target; the photo is never looked at.
        Assert.Equal("1 picture is over its target, in 1 title.", summary);
        Assert.Equal(
            new[]
            {
                Path.Combine("Movies", "Klaus", "poster.jpg") + ": 200KB, target 100KB",
                "Fetches posters from TMDB first, replacing what is there.",
                "Skipped: Family (home videos and photos).",
            },
            lines);
    }

    private string Movie(string name, int year, string[]? tags = null, string? nfo = null)
    {
        var dir = Path.Combine(_movies, name);
        Directory.CreateDirectory(dir);
        if (nfo is not null)
        {
            File.WriteAllText(Path.Combine(dir, "movie.nfo"), nfo);
        }

        _items.Add(new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = year, Path = Path.Combine(dir, name + ".mkv"), Tags = tags ?? [] });
        return dir;
    }

    private ILibraryManager LibraryManager()
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(
        [
            new VirtualFolderInfo { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_movies] },
            new VirtualFolderInfo { Name = "Family", CollectionType = CollectionTypeOptions.homevideos, Locations = [_photos] },
        ]);
        mock.Setup(m => m.FindByPath(It.IsAny<string>(), It.IsAny<bool?>()))
            .Returns((string path, bool? _) => _items.FirstOrDefault(i => i is Folder && string.Equals(i.Path, path, StringComparison.Ordinal)));
        mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                var parent = _items.Single(i => i.Id == q.ParentId);
                return _items.Where(i => i.Id != parent.Id && LibraryPaths.IsUnder(i.Path, parent.Path)).ToList();
            });
        return mock.Object;
    }
}
