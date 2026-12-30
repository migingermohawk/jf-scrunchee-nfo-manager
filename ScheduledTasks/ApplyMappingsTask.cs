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
/// Runs the tag mappings: the ones Run now asked for on the plugin page,
/// otherwise every mapping set to run on schedule (and any with an action
/// left pending by an older page, which is then cleared). Registered with
/// no default triggers: an admin adds one under Dashboard > Scheduled
/// Tasks to run it on a schedule.
/// <see cref="MediaBrowser.Controller.Tasks.ITaskManager"/> never starts a
/// task that is already running, so there is no overlap guard here.
/// </summary>
public class ApplyMappingsTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ApplyMappingsTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApplyMappingsTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ApplyMappingsTask}"/> interface.</param>
    public ApplyMappingsTask(ILibraryManager libraryManager, ILogger<ApplyMappingsTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Apply tags";

    /// <inheritdoc />
    /// <remarks>
    /// Deliberately unchanged from this task's original "apply everything"
    /// version - the Key is this task's identity to Jellyfin, not the class
    /// name, so keeping it stable means upgrading doesn't leave behind an
    /// orphaned entry alongside a new one.
    /// </remarks>
    public string Key => TaskKey;

    /// <summary>
    /// The task's key (kept from the plugin's first name, so existing
    /// Scheduled Tasks triggers keep working).
    /// </summary>
    public const string TaskKey = "ScrunchTaggerApplyAllMappings";

    /// <inheritdoc />
    public string Description =>
        "Adds or removes the tags of every tag mapping set to run on schedule. From the plugin page, Run now runs one mapping.";

    /// <inheritdoc />
    public string Category => "Scrunchee NFO Manager";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // "Run now" runs just the mappings it asked for. Otherwise a row
        // qualifies via its one-off PendingAction (from older pages, cleared
        // after this run) or by running on schedule.
        var runNow = Plugin.Instance!.RunNow.Take(TaskKey);
        var toRun = Plugin.Instance.Configuration.Mappings
            .Where(m => runNow.Count > 0 ? runNow.Contains(m.Id) : m.PendingAction is "Add" or "Remove" || m.ScheduledRun)
            .ToList();

        if (toRun.Count == 0)
        {
            progress.Report(100);
            return;
        }

        var overall = new TaskProgress(progress, toRun.Count);
        for (var i = 0; i < toRun.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapping = toRun[i];
            var effectiveAction = (runNow.Count == 0 && mapping.PendingAction is "Add" or "Remove") ? mapping.PendingAction : mapping.Action;
            var remove = effectiveAction == "Remove";
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            int scanned, changed, nfoFilesUpdated;
            try
            {
                (scanned, changed, nfoFilesUpdated) = await TagSyncEngine
                    .RunAsync(_libraryManager, mapping.FolderPath, mapping.TagNames, remove, cancellationToken, _logger, overall.Part(i))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Stopped or failed: the page still shows when, and how long it ran.
                mapping.LastRunAction = effectiveAction;
                mapping.LastRunAtUtc = DateTime.UtcNow;
                mapping.LastRunItemsScanned = 0;
                mapping.LastRunItemsChanged = 0;
                mapping.LastRunNfoFilesUpdated = 0;
                mapping.LastRunDurationSeconds = stopwatch.Elapsed.TotalSeconds;
                mapping.LastRunEnd = RunEnd.For(ex, cancellationToken);
                Plugin.Instance.SaveConfiguration();
                throw;
            }

            stopwatch.Stop();

            // Recorded here, not just used for the progress bar - a
            // background task has no other way to tell the admin how many
            // items an already-finished run actually touched, so this is
            // what the config page reads to show it under each row.
            mapping.LastRunAction = effectiveAction;
            mapping.LastRunAtUtc = DateTime.UtcNow;
            mapping.LastRunItemsScanned = scanned;
            mapping.LastRunItemsChanged = changed;
            mapping.LastRunNfoFilesUpdated = nfoFilesUpdated;
            mapping.LastRunDurationSeconds = stopwatch.Elapsed.TotalSeconds;
            mapping.LastRunEnd = RunEnd.Finished;

            // Only the one-off flag is cleared - ScheduledRun (if that's
            // what qualified this row) stays set so the next trigger picks
            // it up again. Cleared as each one finishes, not just at the
            // end - if a later mapping throws, the ones already run don't
            // silently re-run their one-off action again next time.
            if (runNow.Count == 0)
            {
                mapping.PendingAction = "None";
            }

            Plugin.Instance.SaveConfiguration();

            overall.PartDone(i);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Enumerable.Empty<TaskTriggerInfo>();
}
