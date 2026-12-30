using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;

/// <summary>
/// Subscribes to Jellyfin's own <see cref="ILibraryManager.ItemAdded"/>
/// event and, after a short admin-configurable delay, checks the new item
/// against every mapping's <em>scheduled</em> flag (<see cref="FolderTagMapping.ScheduledRun"/>,
/// <see cref="FolderEnrichmentMapping.ScheduledRun"/>,
/// <see cref="FolderImageResizeMapping.ScheduledRun"/>). A periodic
/// Scheduled Tasks trigger has to rescan every item under a mapping's
/// folder just to find the few that are new, which is wasted work on a
/// large library. Reacting directly to
/// Jellyfin's own event instead means this only ever does real work when
/// something genuinely new actually exists - no polling, no rescanning
/// items that haven't changed.
///
/// Off by default (<see cref="PluginConfiguration.ItemAddedTriggerEnabled"/>).
/// Registered as a standard <see cref="IHostedService"/> via
/// <see cref="ServiceRegistrator"/> - Jellyfin's own host is a regular
/// ASP.NET Core generic host, so this follows the normal hosted-service
/// lifecycle (constructed via DI, started once at app startup) rather than
/// needing any Jellyfin-specific plugin-entry-point mechanism.
///
/// The debounce delay exists because the event can fire before the item's
/// NFO/metadata is actually ready - either Jellyfin's own refresh hasn't
/// finished writing it yet, or (if a *arr tool is the metadata source) the
/// file landed but Jellyfin's scan beat the full picture being available.
/// Rather than guessing at Jellyfin's internal timing, the delay is a
/// plain, admin-tunable number of seconds.
///
/// Full detail goes to Dashboard &gt; Logs; the plugin's own page keeps
/// only the last <see cref="PluginConfiguration.MaxItemAddedActivityEntries"/>
/// outcomes, which is enough to see what was picked up without a live
/// queue view for something that is normally empty.
/// </summary>
public class ItemAddedWatcherService : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IImageEncoder _imageEncoder;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<ItemAddedWatcherService> _logger;

    // Guards against scheduling the same item twice if ItemAdded somehow
    // fires more than once for it before the first delay elapses (e.g. a
    // metadata-only re-save during the initial scan) - not a correctness
    // issue either way (ApplyToItem/TryEnrichAsync/TryFetchAsync are all
    // idempotent), just avoids redundant work and duplicate log entries.
    private readonly HashSet<Guid> _scheduled = [];
    private readonly object _scheduledLock = new();

    // One item at a time. Importing a season fires ItemAdded for every
    // episode at once, and every one of them would otherwise resize the
    // same season folder and change the activity list together after the
    // same delay. The delay itself still runs in parallel; only the work
    // after it waits its turn.
    private readonly SemaphoreSlim _processingGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemAddedWatcherService"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="imageEncoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface, for a fresh <see cref="DirectoryService"/> per refresh.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ItemAddedWatcherService}"/> interface.</param>
    public ItemAddedWatcherService(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        IImageEncoder imageEncoder,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ILogger<ItemAddedWatcherService> logger)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _imageEncoder = imageEncoder;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        _logger.LogInformation("ItemAddedWatcherService: subscribed to ILibraryManager.ItemAdded.");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        return Task.CompletedTask;
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.ItemAddedTriggerEnabled)
        {
            return;
        }

        var item = e.Item;
        if (!FolderItemWalker.TaggableItemKinds.Contains(item.GetBaseItemKind()))
        {
            return;
        }

        lock (_scheduledLock)
        {
            if (!_scheduled.Add(item.Id))
            {
                return;
            }
        }

        var detectedAtUtc = DateTime.UtcNow;
        var delaySeconds = Math.Max(0, config.ItemAddedDelaySeconds);
        _logger.LogInformation(
            "ItemAddedWatcherService: \"{ItemName}\" added - processing in {Delay}s.",
            item.Name,
            delaySeconds);

        // Fire-and-forget by design - ItemAdded is a synchronous event on
        // Jellyfin's own library-manager thread; blocking it for the
        // configured delay (up to several minutes) would stall whatever
        // triggered the add. Exceptions are caught and logged inside
        // ProcessAfterDelayAsync itself so nothing here needs a top-level
        // try/catch around the fire-and-forget call.
        _ = ProcessAfterDelayAsync(item, detectedAtUtc, delaySeconds);
    }

    private async Task ProcessAfterDelayAsync(BaseItem item, DateTime detectedAtUtc, int delaySeconds)
    {
        try
        {
            if (delaySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds)).ConfigureAwait(false);
            }

            await _processingGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Re-fetched fresh rather than reusing the event's own item
                // reference - the whole point of the delay is giving metadata
                // time to catch up, so this should see whatever's current now,
                // not a stale snapshot from the moment the event fired.
                var current = _libraryManager.GetItemById(item.Id) ?? item;
                try
                {
                    await ProcessItemAsync(current, detectedAtUtc).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Nothing here is cancelled on purpose, so any failure -
                    // an HTTP timeout surfaces as a cancellation - is logged
                    // and listed in Activity instead of vanishing.
                    _logger.LogWarning(ex, "ItemAddedWatcherService: failed processing \"{ItemName}\".", current.Name);
                    AddActivity(current, detectedAtUtc, $"Processing failed: {ex.Message} Details in Dashboard > Logs.");
                }
            }
            finally
            {
                _processingGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ItemAddedWatcherService: failed processing \"{ItemName}\".", item.Name);
        }
        finally
        {
            lock (_scheduledLock)
            {
                _scheduled.Remove(item.Id);
            }
        }
    }

    /// <summary>
    /// The refresh queued after an item was processed. Images always get a
    /// normal refresh with nothing replaced: Jellyfin re-reads a local
    /// picture whose file date changed, and never re-downloads online
    /// artwork over the poster this plugin just chose. Metadata gets a
    /// normal refresh too, unless enrichment changed the NFO: Jellyfin only
    /// re-reads an NFO that is more than a minute newer than the item's last
    /// save, which an NFO written right after the item was added (or right
    /// after its tags were saved) never is, so enriched fields are read back
    /// with a full metadata refresh, as before.
    /// </summary>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="nfoEnriched">Whether enrichment changed the item's NFO.</param>
    /// <returns>The refresh options, with a fresh <see cref="DirectoryService"/>: the server's shared one caches folder listings and file dates for good, so it would not see what was just written.</returns>
    internal static MetadataRefreshOptions BuildRefreshOptions(IFileSystem fileSystem, bool nfoEnriched) =>
        new(new DirectoryService(fileSystem))
        {
            MetadataRefreshMode = nfoEnriched ? MetadataRefreshMode.FullRefresh : MetadataRefreshMode.Default,
            ReplaceAllMetadata = nfoEnriched,
            ImageRefreshMode = MetadataRefreshMode.Default,
            ReplaceAllImages = false,
            IsAutomated = true,
        };

    private async Task ProcessItemAsync(BaseItem item, DateTime detectedAtUtc)
    {
        var config = Plugin.Instance!.Configuration;
        var path = item.Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var summaryParts = new List<string>();
        var cancellationToken = CancellationToken.None;

        // Tagging - every mapping whose folder contains this item and has
        // a scheduled action set.
        foreach (var mapping in config.Mappings.Where(m => m.ScheduledRun && LibraryPaths.IsUnder(path, m.FolderPath)))
        {
            var remove = mapping.Action == "Remove";
            var (itemChanged, nfoChanged) = await TagSyncEngine
                .RunSingleItemAsync(_libraryManager, item, mapping.TagNames, remove, cancellationToken, _logger)
                .ConfigureAwait(false);
            if (itemChanged || nfoChanged)
            {
                summaryParts.Add(remove ? "Tags taken off." : "Tagged.");
            }
        }

        // Enrichment - every mapping whose folder contains this item and
        // is flagged to keep running on schedule.
        var nfoEnriched = false;
        var enrichmentMappings = config.EnrichmentMappings.Where(m => m.ScheduledRun && LibraryPaths.IsUnder(path, m.FolderPath)).ToList();
        if (enrichmentMappings.Count > 0 && !string.IsNullOrWhiteSpace(config.TmdbApiKey))
        {
            using var httpClient = _httpClientFactory.CreateClient();
            foreach (var mapping in enrichmentMappings)
            {
                var (enriched, _) = await TmdbEnrichmentService
                    .TryEnrichAsync(_libraryManager, item, httpClient, config.TmdbApiKey, mapping.Fields, mapping.Overwrite, cancellationToken, _logger)
                    .ConfigureAwait(false);
                if (enriched)
                {
                    nfoEnriched = true;
                    summaryParts.Add("Details filled in from TMDB.");
                }
            }
        }

        // Artwork - every mapping whose folder contains this item and is
        // flagged to keep running on schedule.
        var artworkMappings = config.ImageResizeMappings.Where(m => m.ScheduledRun && LibraryPaths.IsUnder(path, m.FolderPath)).ToList();
        if (artworkMappings.Count > 0)
        {
            using var httpClient = _httpClientFactory.CreateClient();
            foreach (var mapping in artworkMappings)
            {
                var (artworkPulled, imagesResized, bytesSaved) = await ImageResizeEngine
                    .RunSingleItemAsync(
                        _libraryManager,
                        _imageEncoder,
                        item,
                        mapping.TargetSizeKb * 1024L,
                        mapping.FanartTargetSizeKb * 1024L,
                        httpClient,
                        config.TmdbApiKey,
                        mapping.ArtworkFields,
                        cancellationToken,
                        _logger)
                    .ConfigureAwait(false);
                if (artworkPulled > 0 || imagesResized > 0)
                {
                    var fetched = artworkPulled > 0 ? $"{artworkPulled} fetched, " : string.Empty;
                    summaryParts.Add($"Artwork: {fetched}{imagesResized} shrunk, {ImageResizeService.FormatBytes(bytesSaved)} saved.");
                }
            }
        }

        var changedSomething = summaryParts.Count > 0;
        var summary = changedSomething
            ? string.Join(" ", summaryParts)
            : "Nothing to change.";

        // The tagging/enrichment/artwork steps above all write straight to
        // disk (NFO, image files), so Jellyfin is asked to refresh the item
        // and read them back (see BuildRefreshOptions for which kind).
        // Replacing all images would re-download online artwork on servers
        // that use online metadata, and could undo the poster this plugin
        // just chose. Only queued when something was written.
        if (changedSomething)
        {
            _providerManager.QueueRefresh(item.Id, BuildRefreshOptions(_fileSystem, nfoEnriched), RefreshPriority.High);
        }

        _logger.LogInformation(
            "ItemAddedWatcherService: processed \"{ItemName}\" ({Path}) - {Summary}",
            item.Name,
            path,
            summary);

        AddActivity(item, detectedAtUtc, summary);
    }

    /// <summary>
    /// Adds an outcome to the plugin page's Activity list, keeping only the
    /// newest <see cref="PluginConfiguration.MaxItemAddedActivityEntries"/>.
    /// Only called while holding the processing gate.
    /// </summary>
    private static void AddActivity(BaseItem item, DateTime detectedAtUtc, string summary)
    {
        var config = Plugin.Instance!.Configuration;
        var entry = new ItemAddedLogEntry
        {
            ItemName = item.Name ?? item.Path ?? string.Empty,
            Path = item.Path ?? string.Empty,
            DetectedAtUtc = detectedAtUtc,
            ProcessedAtUtc = DateTime.UtcNow,
            Summary = summary,
        };
        config.RecentItemAddedActivity.Insert(0, entry);
        while (config.RecentItemAddedActivity.Count > PluginConfiguration.MaxItemAddedActivityEntries)
        {
            config.RecentItemAddedActivity.RemoveAt(config.RecentItemAddedActivity.Count - 1);
        }

        Plugin.Instance.SaveConfiguration();
    }
}
