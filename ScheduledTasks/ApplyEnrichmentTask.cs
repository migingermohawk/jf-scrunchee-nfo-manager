using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;

/// <summary>
/// Runs the enrichment mappings: the ones Run now asked for on the plugin
/// page, otherwise every mapping set to run on schedule (and any left
/// pending by an older page, which is then cleared). Registered with no
/// default triggers: an admin adds one under Dashboard > Scheduled Tasks
/// to run it on a schedule.
/// </summary>
public class ApplyEnrichmentTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ApplyEnrichmentTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApplyEnrichmentTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ApplyEnrichmentTask}"/> interface.</param>
    public ApplyEnrichmentTask(ILibraryManager libraryManager, IHttpClientFactory httpClientFactory, ILogger<ApplyEnrichmentTask> logger)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Apply enrichment";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <summary>
    /// The task's key.
    /// </summary>
    public const string TaskKey = "ScrunchNfoManagerApplyEnrichment";

    /// <inheritdoc />
    public string Description =>
        "Fills in or replaces details from TMDB for every enrichment mapping set to run on schedule. From the plugin page, Run now runs one mapping.";

    /// <inheritdoc />
    public string Category => "Scrunchee NFO Manager";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        // A row qualifies via either its one-off PendingRun (cleared after
        // this run) or its persistent ScheduledRun (left alone, so a
        // recurring trigger keeps catching new items under this folder on
        // its own - see Configuration.FolderEnrichmentMapping.ScheduledRun's
        // own doc comment).
        var runNow = Plugin.Instance.RunNow.Take(TaskKey);
        var toRun = config.EnrichmentMappings
            .Where(m => runNow.Count > 0 ? runNow.Contains(m.Id) : m.PendingRun || m.ScheduledRun)
            .ToList();

        if (toRun.Count == 0 || string.IsNullOrWhiteSpace(config.TmdbApiKey))
        {
            progress.Report(100);
            return;
        }

        using var httpClient = _httpClientFactory.CreateClient();
        var overall = new TaskProgress(progress, toRun.Count);

        for (var i = 0; i < toRun.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapping = toRun[i];
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            // NFO-16: a scheduled run skips titles unchanged since they were
            // last done; Run now and a pending one-off do every title.
            var skipUnchanged = runNow.Count == 0 && !mapping.PendingRun;
            int scanned, enrichedCount, skipped;
            try
            {
                (scanned, enrichedCount, skipped) = await EnrichmentEngine
                    .RunAsync(
                        _libraryManager,
                        httpClient,
                        mapping.FolderPath,
                        config.TmdbApiKey,
                        mapping.Fields,
                        mapping.Overwrite,
                        cancellationToken,
                        _logger,
                        overall.Part(i),
                        Plugin.Instance.Memory,
                        skipUnchanged)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Stopped or failed: the page still shows when, and how long it ran.
                mapping.LastRunAtUtc = DateTime.UtcNow;
                mapping.LastRunItemsScanned = 0;
                mapping.LastRunItemsEnriched = 0;
                mapping.LastRunItemsSkipped = 0;
                mapping.LastRunDurationSeconds = stopwatch.Elapsed.TotalSeconds;
                mapping.LastRunEnd = RunEnd.For(ex, cancellationToken);
                Plugin.Instance.SaveConfiguration();
                throw;
            }

            stopwatch.Stop();

            mapping.LastRunAtUtc = DateTime.UtcNow;
            mapping.LastRunItemsScanned = scanned;
            mapping.LastRunItemsSkipped = skipped;
            mapping.LastRunItemsEnriched = enrichedCount;
            mapping.LastRunDurationSeconds = stopwatch.Elapsed.TotalSeconds;
            mapping.LastRunEnd = RunEnd.Finished;
            mapping.PendingRun = false;
            Plugin.Instance.SaveConfiguration();

            overall.PartDone(i);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Enumerable.Empty<TaskTriggerInfo>();
}
