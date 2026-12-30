using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// The tasks report progress as they go through the titles, not only after
/// a whole mapping, so the plugin page's bar and Dashboard > Scheduled
/// Tasks move during a long run (found on a real server: an artwork run
/// over one library sat at 0% until it ended).
/// </summary>
[Collection(PluginInstance.Collection)]
public sealed class TaskProgressTests : IDisposable
{
    private const int Titles = 20;
    private const int BigFileBytes = 300 * 1024;

    private readonly string _root;
    private readonly string _movies;
    private readonly Folder _library;
    private readonly List<BaseItem> _items = new();

    public TaskProgressTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-progress-" + Guid.NewGuid().ToString("N"));
        _movies = Path.Combine(_root, "Movies");
        _library = new Folder { Id = Guid.NewGuid(), Path = _movies };
        for (var n = 1; n <= Titles; n++)
        {
            var dir = Path.Combine(_movies, $"Film {n} (2020)");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "poster.jpg"), new byte[BigFileBytes]);
            _items.Add(new Movie { Id = Guid.NewGuid(), Name = $"Film {n}", Path = Path.Combine(dir, $"Film {n} (2020).mkv"), Tags = ["old"] });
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
    public void A_part_reports_into_the_whole_task()
    {
        var seen = new Recorder();
        var overall = new TaskProgress(seen, parts: 2);

        overall.Part(1).Report(0.5);

        Assert.Equal([75.0], seen.Values);
    }

    [Fact]
    public void Small_steps_are_passed_on_once_per_percent_and_the_end_always()
    {
        var seen = new Recorder();
        var overall = new TaskProgress(seen, parts: 1, minInterval: TimeSpan.FromHours(1));
        var part = overall.Part(0);

        for (var step = 1; step <= 1000; step++)
        {
            part.Report(step / 1000.0);
        }

        Assert.InRange(seen.Values.Count, 90, 101);
        Assert.Equal(100, seen.Values[^1]);
        Assert.All(seen.Values.Zip(seen.Values.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 1 || pair.Second == 100));
    }

    [Fact]
    public void Progress_never_goes_back()
    {
        var seen = new Recorder();
        var overall = new TaskProgress(seen, parts: 2, minInterval: TimeSpan.Zero);

        overall.Part(1).Report(0.2);
        overall.Part(0).Report(0.9);
        overall.Done();

        Assert.Equal([60.0, 100.0], seen.Values);
    }

    [Fact]
    public async Task An_artwork_run_over_one_library_moves_while_it_runs()
    {
        var config = PluginInstance.Start(_root);
        config.ImageResizeMappings.Add(new FolderImageResizeMapping { FolderPath = _movies, TargetSizeKb = 100, FanartTargetSizeKb = 300, ScheduledRun = true });
        var seen = new Recorder();

        await new ApplyImageResizeTask(Library().Object, Encoder(), Mock.Of<IHttpClientFactory>(), NullLogger<ApplyImageResizeTask>.Instance)
            .ExecuteAsync(seen, CancellationToken.None);

        AssertMovesDuringTheRun(seen);
        Assert.Equal(Titles, config.ImageResizeMappings[0].LastRunImagesResized);
    }

    [Fact]
    public async Task A_tag_run_moves_while_it_runs()
    {
        var config = PluginInstance.Start(_root);
        config.Mappings.Add(new FolderTagMapping { FolderPath = _movies, TagNames = ["new"], Action = "Add", ScheduledRun = true });
        var seen = new Recorder();

        await new ApplyMappingsTask(Library().Object, NullLogger<ApplyMappingsTask>.Instance).ExecuteAsync(seen, CancellationToken.None);

        AssertMovesDuringTheRun(seen);
    }

    [Fact]
    public async Task An_enrichment_run_moves_while_it_runs()
    {
        var config = PluginInstance.Start(_root, new PluginConfiguration { TmdbApiKey = "key" });
        config.EnrichmentMappings.Add(new FolderEnrichmentMapping { FolderPath = _movies, Fields = ["plot"], ScheduledRun = true });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        var seen = new Recorder();

        // No NFO files, so no title calls TMDB; each one still counts.
        await new ApplyEnrichmentTask(Library().Object, factory.Object, NullLogger<ApplyEnrichmentTask>.Instance)
            .ExecuteAsync(seen, CancellationToken.None);

        AssertMovesDuringTheRun(seen);
    }

    [Fact]
    public async Task Removing_a_tag_everywhere_moves_while_it_runs()
    {
        PluginInstance.Start(_root);
        Plugin.Instance!.PendingPurgeTagName = "old";
        var seen = new Recorder();

        await new PurgeTagTask(Library().Object, NullLogger<PurgeTagTask>.Instance).ExecuteAsync(seen, CancellationToken.None);

        AssertMovesDuringTheRun(seen);
        Assert.All(_items, i => Assert.DoesNotContain("old", i.Tags));
    }

    private static void AssertMovesDuringTheRun(Recorder seen)
    {
        var during = seen.Values.Where(v => v > 0 && v < 100).ToList();
        Assert.True(during.Count >= Titles / 2, $"Only {during.Count} reports before the end: {string.Join(", ", seen.Values)}");
        Assert.Equal(100, seen.Values[^1]);
        Assert.Equal(seen.Values.OrderBy(v => v), seen.Values);
    }

    private Mock<ILibraryManager> Library()
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(
            [new VirtualFolderInfo { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_movies] }]);
        mock.Setup(m => m.FindByPath(_movies, true)).Returns(_library);
        mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => _items.ToList());
        return mock;
    }

    private static IImageEncoder Encoder()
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
                File.WriteAllBytes(output, new byte[10 * 1024]);
                return output;
            });
        return mock.Object;
    }

    private sealed class Recorder : IProgress<double>
    {
        public List<double> Values { get; } = new();

        public void Report(double value) => Values.Add(value);
    }
}
