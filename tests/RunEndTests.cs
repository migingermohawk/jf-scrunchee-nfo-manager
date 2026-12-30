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
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// A run that is stopped part-way or fails is still recorded with when it
/// ran, how long it ran and how it ended, so the plugin page can show
/// "stopped after 3 min 5 s" instead of the run before it.
/// </summary>
[Collection(PluginInstance.Collection)]
public sealed class RunEndTests : IDisposable
{
    private const int Titles = 20;

    private readonly string _root;
    private readonly string _movies;
    private readonly Folder _library;
    private readonly List<BaseItem> _items = new();

    public RunEndTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-run-end-" + Guid.NewGuid().ToString("N"));
        _movies = Path.Combine(_root, "Movies");
        _library = new Folder { Id = Guid.NewGuid(), Path = _movies };
        for (var n = 1; n <= Titles; n++)
        {
            var dir = Path.Combine(_movies, $"Film {n} (2020)");
            Directory.CreateDirectory(dir);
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

    public static TheoryData<string> Kinds => new() { "tags", "enrichment", "artwork", "purge" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_stopped_run_is_recorded_with_how_long_it_ran(string kind)
    {
        var config = Setup(kind);
        using var stop = new CancellationTokenSource();
        var progress = new StopPartWay(stop);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TaskFor(kind, Library(fail: false)).ExecuteAsync(progress, stop.Token));

        var (at, seconds, end) = Recorded(config, kind);
        Assert.NotNull(at);
        Assert.True(seconds > 0);
        Assert.Equal("Stopped", end);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_failed_run_is_recorded_with_how_long_it_ran(string kind)
    {
        var config = Setup(kind);

        await Assert.ThrowsAsync<InvalidOperationException>(() => TaskFor(kind, Library(fail: true)).ExecuteAsync(new Progress<double>(), CancellationToken.None));

        var (at, seconds, end) = Recorded(config, kind);
        Assert.NotNull(at);
        Assert.True(seconds > 0);
        Assert.Equal("Failed", end);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_finished_run_says_so(string kind)
    {
        var config = Setup(kind);

        await TaskFor(kind, Library(fail: false)).ExecuteAsync(new Progress<double>(), CancellationToken.None);

        var (_, seconds, end) = Recorded(config, kind);
        Assert.True(seconds > 0);
        Assert.Equal("Finished", end);
    }

    private PluginConfiguration Setup(string kind)
    {
        var config = PluginInstance.Start(_root, new PluginConfiguration { TmdbApiKey = "key" });
        switch (kind)
        {
            case "tags":
                config.Mappings.Add(new FolderTagMapping { FolderPath = _movies, TagNames = ["new"], Action = "Add", ScheduledRun = true });
                break;
            case "enrichment":
                config.EnrichmentMappings.Add(new FolderEnrichmentMapping { FolderPath = _movies, Fields = ["plot"], ScheduledRun = true });
                break;
            case "artwork":
                config.ImageResizeMappings.Add(new FolderImageResizeMapping { FolderPath = _movies, TargetSizeKb = 100, FanartTargetSizeKb = 300, ScheduledRun = true });
                break;
            default:
                Plugin.Instance!.PendingPurgeTagName = "old";
                break;
        }

        return config;
    }

    private static (DateTime? At, double Seconds, string End) Recorded(PluginConfiguration config, string kind) => kind switch
    {
        "tags" => (config.Mappings[0].LastRunAtUtc, config.Mappings[0].LastRunDurationSeconds, config.Mappings[0].LastRunEnd),
        "enrichment" => (config.EnrichmentMappings[0].LastRunAtUtc, config.EnrichmentMappings[0].LastRunDurationSeconds, config.EnrichmentMappings[0].LastRunEnd),
        "artwork" => (config.ImageResizeMappings[0].LastRunAtUtc, config.ImageResizeMappings[0].LastRunDurationSeconds, config.ImageResizeMappings[0].LastRunEnd),
        _ => (config.LastPurgeAtUtc, config.LastPurgeDurationSeconds, config.LastPurgeEnd),
    };

    private static IScheduledTask TaskFor(string kind, ILibraryManager library)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        return kind switch
        {
            "tags" => new ApplyMappingsTask(library, NullLogger<ApplyMappingsTask>.Instance),
            "enrichment" => new ApplyEnrichmentTask(library, factory.Object, NullLogger<ApplyEnrichmentTask>.Instance),
            "artwork" => new ApplyImageResizeTask(library, Mock.Of<IImageEncoder>(), factory.Object, NullLogger<ApplyImageResizeTask>.Instance),
            _ => new PurgeTagTask(library, NullLogger<PurgeTagTask>.Instance),
        };
    }

    private ILibraryManager Library(bool fail)
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(
            [new VirtualFolderInfo { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_movies] }]);
        mock.Setup(m => m.FindByPath(_movies, true)).Returns(_library);
        if (fail)
        {
            mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Throws(new InvalidOperationException("The library is not available."));
        }
        else
        {
            mock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => _items.ToList());
        }

        return mock.Object;
    }

    /// <summary>Presses Stop as soon as the run reports that it is on its way.</summary>
    private sealed class StopPartWay(CancellationTokenSource stop) : IProgress<double>
    {
        public void Report(double value)
        {
            if (value > 0 && value < 100)
            {
                stop.Cancel();
            }
        }
    }
}
