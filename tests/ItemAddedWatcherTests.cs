using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-04: new items are processed one at a time. NFO-06: the refresh
/// queued afterwards never replaces images, and is a normal one unless
/// enrichment changed the NFO.
/// </summary>
[Collection(PluginInstance.Collection)]
public sealed class ItemAddedWatcherTests : IDisposable
{
    private const int BigFileBytes = 300 * 1024;

    private readonly string _root;
    private readonly object _lock = new();
    private readonly List<MetadataRefreshOptions> _refreshes = new();
    private int _inEncoder;
    private int _maxInEncoder;

    public ItemAddedWatcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-watcher-" + Guid.NewGuid().ToString("N"));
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
    public void Pictures_and_tags_get_a_normal_refresh_that_replaces_nothing()
    {
        var options = ItemAddedWatcherService.BuildRefreshOptions(Mock.Of<IFileSystem>(), nfoEnriched: false);

        Assert.Equal(MetadataRefreshMode.Default, options.MetadataRefreshMode);
        Assert.Equal(MetadataRefreshMode.Default, options.ImageRefreshMode);
        Assert.False(options.ReplaceAllMetadata);
        Assert.False(options.ReplaceAllImages);
    }

    [Fact]
    public void An_enriched_nfo_is_read_back_but_images_are_never_replaced()
    {
        var options = ItemAddedWatcherService.BuildRefreshOptions(Mock.Of<IFileSystem>(), nfoEnriched: true);

        Assert.Equal(MetadataRefreshMode.FullRefresh, options.MetadataRefreshMode);
        Assert.True(options.ReplaceAllMetadata);
        Assert.Equal(MetadataRefreshMode.Default, options.ImageRefreshMode);
        Assert.False(options.ReplaceAllImages);
    }

    [Fact]
    public void Every_refresh_looks_at_the_files_afresh()
    {
        var fileSystem = Mock.Of<IFileSystem>();

        Assert.NotSame(
            ItemAddedWatcherService.BuildRefreshOptions(fileSystem, false).DirectoryService,
            ItemAddedWatcherService.BuildRefreshOptions(fileSystem, false).DirectoryService);
    }

    [Fact]
    public async Task A_season_of_new_episodes_is_processed_one_at_a_time()
    {
        var tv = Path.Combine(_root, "TV");
        var season = Path.Combine(tv, "Show", "Season 01");
        Directory.CreateDirectory(season);
        foreach (var name in new[] { "poster.jpg", "Show S01E01-thumb.jpg", "Show S01E02-thumb.jpg", "Show S01E03-thumb.jpg" })
        {
            File.WriteAllBytes(Path.Combine(season, name), new byte[BigFileBytes]);
        }

        var episodes = Enumerable.Range(1, 3)
            .Select(n => new Episode { Id = Guid.NewGuid(), Name = $"Episode {n}", Path = Path.Combine(season, $"Show S01E0{n}.mkv") })
            .ToList();

        var config = StartPlugin();
        config.ItemAddedTriggerEnabled = true;
        config.ItemAddedDelaySeconds = 1;
        config.ImageResizeMappings.Add(new FolderImageResizeMapping { FolderPath = tv, TargetSizeKb = 100, ScheduledRun = true });

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => episodes.FirstOrDefault(e => e.Id == id));
        libraryManager.Setup(m => m.GetVirtualFolders()).Returns(
            [new VirtualFolderInfo { Name = "TV", CollectionType = CollectionTypeOptions.tvshows, Locations = [tv] }]);

        var providerManager = new Mock<IProviderManager>();
        providerManager
            .Setup(m => m.QueueRefresh(It.IsAny<Guid>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<RefreshPriority>()))
            .Callback((Guid _, MetadataRefreshOptions o, RefreshPriority _) =>
            {
                lock (_lock)
                {
                    _refreshes.Add(o);
                }
            });

        var watcher = new ItemAddedWatcherService(
            libraryManager.Object,
            Mock.Of<IHttpClientFactory>(),
            SlowEncoder(),
            providerManager.Object,
            Mock.Of<IFileSystem>(),
            NullLogger<ItemAddedWatcherService>.Instance);
        await watcher.StartAsync(CancellationToken.None);

        // Jellyfin fires ItemAdded for every episode of the season together.
        foreach (var episode in episodes)
        {
            libraryManager.Raise(m => m.ItemAdded += null, libraryManager.Object, new ItemChangeEventArgs { Item = episode });
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (config.RecentItemAddedActivity.Count < episodes.Count && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await watcher.StopAsync(CancellationToken.None);

        Assert.Equal(episodes.Count, config.RecentItemAddedActivity.Count);
        // Plain summaries for the page (NFO-08): no folder paths, no byte counts.
        var shrunk = 0;
        Assert.All(config.RecentItemAddedActivity, e =>
        {
            var m = Regex.Match(e.Summary, @"^(?:Nothing to change\.|Artwork: (\d+) shrunk, [\d.,]+(?:KB|MB) saved\.)$");
            Assert.True(m.Success, e.Summary);
            shrunk += m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        });
        Assert.Equal(4, shrunk);
        Assert.Equal(1, _maxInEncoder);
        // Every picture shrunk once and intact, nothing left behind.
        Assert.All(Directory.GetFiles(season), f => Assert.Equal(10 * 1024, new FileInfo(f).Length));
        Assert.DoesNotContain(Directory.GetFiles(season), f => Path.GetFileName(f).StartsWith('.'));
        Assert.NotEmpty(_refreshes);
        Assert.All(_refreshes, o =>
        {
            Assert.Equal(MetadataRefreshMode.Default, o.ImageRefreshMode);
            Assert.False(o.ReplaceAllMetadata || o.ReplaceAllImages);
        });
    }

    [Fact]
    public async Task A_failure_while_processing_is_listed_in_activity()
    {
        var tv = Path.Combine(_root, "TV");
        var season = Path.Combine(tv, "Show", "Season 01");
        Directory.CreateDirectory(season);
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Episode 1", Path = Path.Combine(season, "Show S01E01.mkv") };

        var config = StartPlugin();
        config.ItemAddedTriggerEnabled = true;
        config.ItemAddedDelaySeconds = 0;
        config.ImageResizeMappings.Add(new FolderImageResizeMapping { FolderPath = tv, TargetSizeKb = 100, ScheduledRun = true });

        // An HTTP timeout surfaces as a cancellation, which used to slip past
        // the watcher's catch and leave no trace on the page.
        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(It.IsAny<Guid>())).Returns(episode);
        libraryManager.Setup(m => m.GetVirtualFolders())
            .Throws(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));

        var watcher = new ItemAddedWatcherService(
            libraryManager.Object,
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IImageEncoder>(),
            Mock.Of<IProviderManager>(),
            Mock.Of<IFileSystem>(),
            NullLogger<ItemAddedWatcherService>.Instance);
        await watcher.StartAsync(CancellationToken.None);
        libraryManager.Raise(m => m.ItemAdded += null, libraryManager.Object, new ItemChangeEventArgs { Item = episode });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (config.RecentItemAddedActivity.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await watcher.StopAsync(CancellationToken.None);

        var entry = Assert.Single(config.RecentItemAddedActivity);
        Assert.Equal("Episode 1", entry.ItemName);
        Assert.StartsWith("Processing failed: The request was canceled", entry.Summary, StringComparison.Ordinal);
    }

    private PluginConfiguration StartPlugin() => PluginInstance.Start(_root);

    /// <summary>
    /// An encoder that takes a little while per picture and records how
    /// many pictures it was asked to encode at the same time.
    /// </summary>
    private IImageEncoder SlowEncoder()
    {
        var mock = new Mock<IImageEncoder>();
        mock.Setup(m => m.GetImageSize(It.IsAny<string>())).Returns(new ImageDimensions(2000, 3000));
        mock.Setup(m => m.EncodeImage(
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<ImageOrientation?>(),
                It.IsAny<int>(),
                It.IsAny<ImageProcessingOptions>(),
                It.IsAny<ImageFormat>()))
            .Returns((string _, DateTime _, string output, bool _, ImageOrientation? _, int _, ImageProcessingOptions _, ImageFormat _) =>
            {
                var now = Interlocked.Increment(ref _inEncoder);
                lock (_lock)
                {
                    _maxInEncoder = Math.Max(_maxInEncoder, now);
                }

                Thread.Sleep(40);
                File.WriteAllBytes(output, new byte[10 * 1024]);
                Interlocked.Decrement(ref _inEncoder);
                return output;
            });
        return mock.Object;
    }
}
