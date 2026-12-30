using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;

/// <summary>
/// Runs the artwork mappings: the ones Run now asked for on the plugin
/// page, otherwise every mapping set to run on schedule (and any left
/// pending by an older page, which is then cleared). Registered with no
/// default triggers: an admin adds one under Dashboard > Scheduled Tasks
/// to run it on a schedule.
/// </summary>
public class ApplyImageResizeTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IImageEncoder _imageEncoder;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ApplyImageResizeTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApplyImageResizeTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="imageEncoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface - used only for mappings whose <see cref="Configuration.FolderImageResizeMapping.ArtworkFields"/> isn't empty.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ApplyImageResizeTask}"/> interface.</param>
    public ApplyImageResizeTask(
        ILibraryManager libraryManager,
        IImageEncoder imageEncoder,
        IHttpClientFactory httpClientFactory,
        ILogger<ApplyImageResizeTask> logger)
    {
        _libraryManager = libraryManager;
        _imageEncoder = imageEncoder;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Apply artwork";

    /// <inheritdoc />
    public string Key => TaskKey;

    /// <summary>
    /// The task's key (kept from the task's first name, so existing
    /// Scheduled Tasks triggers keep working).
    /// </summary>
    public const string TaskKey = "ScrunchNfoManagerApplyImageResize";

    /// <inheritdoc />
    public string Description =>
        "Fetches artwork from TMDB and shrinks pictures for every artwork mapping set to run on schedule. From the plugin page, Run now runs one mapping.";

    /// <inheritdoc />
    public string Category => "Scrunchee NFO Manager";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        // A row qualifies via either its one-off PendingRun (cleared after
        // this run) or its persistent ScheduledRun (left alone, so a
        // recurring trigger keeps catching new items under this folder on
        // its own - see Configuration.FolderImageResizeMapping.ScheduledRun's
        // own doc comment).
        var runNow = Plugin.Instance.RunNow.Take(TaskKey);
        var toRun = config.ImageResizeMappings
            .Where(m => runNow.Count > 0 ? runNow.Contains(m.Id) : m.PendingRun || m.ScheduledRun)
            .ToList();

        if (toRun.Count == 0)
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
            // NFO-16: a scheduled run skips fetching artwork again for titles
            // done lately; Run now and a pending one-off fetch for every title.
            var skipUnchanged = runNow.Count == 0 && !mapping.PendingRun;
            int scanned, artworkPulled, resizedCount, skipped;
            long bytesSaved;
            try
            {
                (scanned, artworkPulled, resizedCount, bytesSaved, skipped) = await ImageResizeEngine.RunAsync(
                        _libraryManager,
                        _imageEncoder,
                        mapping.FolderPath,
                        mapping.TargetSizeKb * 1024L,
                        mapping.FanartTargetSizeKb * 1024L,
                        httpClient,
                        config.TmdbApiKey,
                        mapping.ArtworkFields,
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
                mapping.LastRunArtworkPulled = 0;
                mapping.LastRunImagesResized = 0;
                mapping.LastRunBytesSaved = 0;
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
            mapping.LastRunArtworkPulled = artworkPulled;
            mapping.LastRunImagesResized = resizedCount;
            mapping.LastRunBytesSaved = bytesSaved;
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
