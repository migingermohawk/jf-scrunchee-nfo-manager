using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;

/// <summary>
/// Runs the Danger zone's "remove this tag everywhere" action in the
/// background instead of blocking the config page's HTTP request for it.
/// That request used to run <see cref="TagSyncEngine.PurgeTagEverywhereAsync"/>
/// synchronously, but an unscoped, whole-server scan can run long enough
/// that the browser's request gives up and reports a failure while the
/// server carries on and finishes the purge. Moving it onto the
/// same background-task mechanism <see cref="ApplyMappingsTask"/> already
/// uses for the same reason removes the false-failure risk entirely -
/// there's no HTTP response for a slow purge to outrun.
/// </summary>
public class PurgeTagTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PurgeTagTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PurgeTagTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{PurgeTagTask}"/> interface.</param>
    public PurgeTagTask(ILibraryManager libraryManager, ILogger<PurgeTagTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Remove a tag everywhere";

    /// <inheritdoc />
    public string Key => "ScrunchTaggerPurgeTag";

    /// <inheritdoc />
    public string Description => "Removes the tag chosen on the plugin page from every title on the server. Start it from the plugin page.";

    /// <inheritdoc />
    public string Category => "Scrunchee NFO Manager";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var tagName = Plugin.Instance!.PendingPurgeTagName;
        if (string.IsNullOrWhiteSpace(tagName))
        {
            // Run from Dashboard > Scheduled Tasks without a tag chosen in
            // the plugin page's Danger zone: nothing to do.
            progress.Report(100);
            return;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var overall = new TaskProgress(progress, 1);
        var config = Plugin.Instance.Configuration;
        int scanned, changed, nfoFilesUpdated;
        try
        {
            (scanned, changed, nfoFilesUpdated) = await TagSyncEngine
                .PurgeTagEverywhereAsync(_libraryManager, tagName, cancellationToken, _logger, overall.Part(0))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Stopped or failed: the page still shows when, and how long it ran.
            config.LastPurgeTagName = tagName;
            config.LastPurgeAtUtc = DateTime.UtcNow;
            config.LastPurgeItemsScanned = 0;
            config.LastPurgeItemsChanged = 0;
            config.LastPurgeNfoFilesUpdated = 0;
            config.LastPurgeDurationSeconds = stopwatch.Elapsed.TotalSeconds;
            config.LastPurgeEnd = RunEnd.For(ex, cancellationToken);
            Plugin.Instance.SaveConfiguration();
            throw;
        }

        stopwatch.Stop();

        config.LastPurgeTagName = tagName;
        config.LastPurgeAtUtc = DateTime.UtcNow;
        config.LastPurgeItemsScanned = scanned;
        config.LastPurgeItemsChanged = changed;
        config.LastPurgeNfoFilesUpdated = nfoFilesUpdated;
        config.LastPurgeDurationSeconds = stopwatch.Elapsed.TotalSeconds;
        config.LastPurgeEnd = RunEnd.Finished;
        Plugin.Instance.PendingPurgeTagName = null;
        Plugin.Instance.SaveConfiguration();

        overall.Done();
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Enumerable.Empty<TaskTriggerInfo>();
}
