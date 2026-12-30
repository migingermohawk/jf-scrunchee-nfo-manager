using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ScrunchNfoManager.Configuration;

/// <summary>
/// One saved folder-path -> tag rule. A flat POCO list, not a
/// <see cref="Dictionary{TKey,TValue}"/> - Jellyfin's plugin config
/// serializer is the standard .NET <c>XmlSerializer</c>, which doesn't
/// support dictionaries directly (same reasoning as jf-scrunchee-plugin's
/// own <c>UserScrobKey</c>/<c>UserSeerrLink</c> lists).
/// </summary>
public class FolderTagMapping
{
    /// <summary>
    /// Gets or sets a stable id for this mapping, generated once when the
    /// admin first adds it - used to target a single row for an apply,
    /// remove, or delete action without relying on its position in the list.
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gets or sets the absolute folder path (as Jellyfin sees it on disk)
    /// this mapping applies to. Every media item under this path, including
    /// all sub-folders, is in scope.
    /// </summary>
    public string FolderPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the tags this mapping applies (or removes) across every
    /// media item under <see cref="FolderPath"/> - one run touches all of
    /// them together, as one unit.
    /// </summary>
    public List<string> TagNames { get; set; } = new();

    /// <summary>
    /// Gets or sets a one-off action the "Apply tags" task performs for this
    /// row the next time it runs - one of <c>"None"</c> (the default),
    /// <c>"Add"</c>, or <c>"Remove"</c> - cleared back to <c>"None"</c> once
    /// run. Set by older versions of the plugin page; the current page uses
    /// Run now instead, and the setting is kept so a pending action saved
    /// before an update still runs once.
    /// </summary>
    public string PendingAction { get; set; } = "None";

    /// <summary>
    /// Gets or sets how older versions ran this mapping on schedule: one of
    /// <c>"None"</c>, <c>"Add"</c> or <c>"Remove"</c>. Converted once at
    /// start-up into <see cref="Action"/> and <see cref="ScheduledRun"/>
    /// (see <see cref="Plugin.ConvertOldSettings"/>); kept so settings saved
    /// by an older version still convert. Nothing else reads it.
    /// </summary>
    public string ScheduledAction { get; set; } = "None";

    /// <summary>
    /// Gets or sets what this mapping does when it runs: <c>"Add"</c> (the
    /// default) adds its tags, <c>"Remove"</c> takes them off. Used by "Run
    /// now" and, when <see cref="ScheduledRun"/> is on, by every scheduled
    /// run and by newly added items.
    /// </summary>
    public string Action { get; set; } = "Add";

    /// <summary>
    /// Gets or sets whether this mapping runs on schedule: every time a
    /// Scheduled Tasks trigger on "Apply tags" fires, and for newly added
    /// items when automatic processing is on. Replaces
    /// <see cref="ScheduledAction"/>, which is converted once at start-up
    /// (see <see cref="Plugin.ConvertOldSettings"/>).
    /// </summary>
    public bool ScheduledRun { get; set; }

    /// <summary>
    /// Gets or sets which action last actually ran for this mapping -
    /// <c>"Add"</c> or <c>"Remove"</c> - or empty if it's never been run.
    /// Set by <see cref="ScheduledTasks.ApplyMappingsTask"/> right after it
    /// finishes this mapping, alongside <see cref="LastRunAtUtc"/>,
    /// <see cref="LastRunItemsScanned"/>, and <see cref="LastRunItemsChanged"/>
    /// - together these are what the config page shows under each row so
    /// there's a durable answer to "how many items did that actually touch",
    /// since a background task run has no other way to report a result back.
    /// </summary>
    public string LastRunAction { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when this mapping last actually ran, in UTC.
    /// </summary>
    public DateTime? LastRunAtUtc { get; set; }

    /// <summary>
    /// Gets or sets how many items were found under the folder on the last run.
    /// </summary>
    public int LastRunItemsScanned { get; set; }

    /// <summary>
    /// Gets or sets how many of those items were actually changed on the
    /// last run - the rest already matched the target state, so they were
    /// left alone.
    /// </summary>
    public int LastRunItemsChanged { get; set; }

    /// <summary>
    /// Gets or sets how many NFO files were patched to match on the last
    /// run (see <see cref="Services.NfoService"/>) - always &lt;=
    /// <see cref="LastRunItemsChanged"/>, since only Movie/Series/Episode
    /// items with an existing NFO file are eligible.
    /// </summary>
    public int LastRunNfoFilesUpdated { get; set; }

    /// <summary>
    /// Gets or sets how long the last run took, in seconds, to judge how
    /// long a large folder takes before running it again.
    /// </summary>
    public double LastRunDurationSeconds { get; set; }

    /// <summary>
    /// Gets or sets how the last run ended: <c>"Finished"</c>,
    /// <c>"Stopped"</c> (Stop on the plugin page or under Scheduled Tasks)
    /// or <c>"Failed"</c>. Empty for runs recorded by older versions, which
    /// only recorded finished runs. A run that was cut short keeps its time
    /// and duration but no counts.
    /// </summary>
    public string LastRunEnd { get; set; } = string.Empty;
}

/// <summary>
/// One saved folder-path -> TMDB-enrichment rule, the enrichment
/// equivalent of <see cref="FolderTagMapping"/>. Running it fills in only
/// the selected <see cref="Fields"/> that are currently empty/missing in
/// each eligible item's NFO - existing values are never overwritten, so
/// this is purely additive: the NFO file, not only Jellyfin's database,
/// ends up with the complete metadata.
/// </summary>
public class FolderEnrichmentMapping
{
    /// <summary>
    /// Gets or sets a stable id for this mapping, same reasoning as
    /// <see cref="FolderTagMapping.Id"/>.
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gets or sets the absolute folder path this mapping applies to.
    /// Every Movie/Series/Episode item under this path, including all
    /// sub-folders, is in scope.
    /// </summary>
    public string FolderPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets which fields to fill in from TMDB - a subset of
    /// <see cref="Services.TmdbEnrichmentService.SupportedFields"/>
    /// (<c>"studio"</c>, <c>"genre"</c>, <c>"plot"</c>, <c>"rating"</c>,
    /// <c>"premiered"</c>, <c>"actor"</c>).
    /// </summary>
    public List<string> Fields { get; set; } = new();

    /// <summary>
    /// Gets or sets whether this mapping replaces every selected field's
    /// value with TMDB's, regardless of whether it's already populated -
    /// <c>false</c> (default) only fills fields that are currently empty.
    /// Gap-fill alone can never correct a field that holds stale or wrong
    /// data.
    /// </summary>
    public bool Overwrite { get; set; }

    /// <summary>
    /// Gets or sets whether the "Apply enrichment" task runs this mapping
    /// once the next time it runs - cleared back to <c>false</c> once run,
    /// same pattern as <see cref="FolderTagMapping.PendingAction"/>.
    /// </summary>
    public bool PendingRun { get; set; }

    /// <summary>
    /// Gets or sets whether a recurring Scheduled Tasks trigger on "Apply
    /// enrichment" should keep running this mapping every time it fires -
    /// <c>false</c> (default) means a schedule trigger never touches this
    /// row. Unlike <see cref="PendingRun"/>, this is <em>not</em> cleared
    /// after a run - same reasoning and explicit direction as
    /// <see cref="FolderTagMapping.ScheduledAction"/>'s own doc comment.
    /// Safe to leave on indefinitely: a field that's already populated (or,
    /// with <see cref="Overwrite"/> off, any field that's empty but TMDB
    /// has no better answer for) is simply skipped on every re-run.
    /// </summary>
    public bool ScheduledRun { get; set; }

    /// <summary>
    /// Gets or sets when this mapping last actually ran, in UTC.
    /// </summary>
    public DateTime? LastRunAtUtc { get; set; }

    /// <summary>
    /// Gets or sets how many eligible items (Movie/Series/Episode with an
    /// existing NFO) were found under the folder on the last run.
    /// </summary>
    public int LastRunItemsScanned { get; set; }

    /// <summary>
    /// Gets or sets how many NFO files actually had at least one field
    /// filled in on the last run - items that already had every selected
    /// field populated are left untouched and don't count here.
    /// </summary>
    public int LastRunItemsEnriched { get; set; }

    /// <summary>
    /// Gets or sets how many titles the last scheduled run skipped because
    /// they were unchanged since they were last done (NFO-16).
    /// </summary>
    public int LastRunItemsSkipped { get; set; }

    /// <summary>
    /// Gets or sets how long the last run took, in seconds - a TMDB lookup
    /// per eligible item adds up fast on a large folder, so this matters
    /// more here than for Tagging's own (purely local) runs.
    /// </summary>
    public double LastRunDurationSeconds { get; set; }

    /// <summary>
    /// Gets or sets how the last run ended: <c>"Finished"</c>,
    /// <c>"Stopped"</c> (Stop on the plugin page or under Scheduled Tasks)
    /// or <c>"Failed"</c>. Empty for runs recorded by older versions, which
    /// only recorded finished runs. A run that was cut short keeps its time
    /// and duration but no counts.
    /// </summary>
    public string LastRunEnd { get; set; } = string.Empty;
}

/// <summary>
/// One saved folder-path -> artwork-resize rule, the image counterpart to
/// <see cref="FolderEnrichmentMapping"/>. Running it re-encodes every
/// supported image file (poster/fanart/backdrop/season-poster/...) found in
/// each eligible item's own folder down toward <see cref="TargetSizeKb"/>,
/// in place (smaller artwork makes the API and clients faster), preserving as much
/// quality as the target size allows (<see cref="Services.ImageResizeService"/>
/// tries a quality/dimension ladder and only trades away as much as
/// actually needed for each specific image).
/// </summary>
public class FolderImageResizeMapping
{
    /// <summary>
    /// The default for <see cref="FanartTargetSizeKb"/>, in kilobytes.
    /// </summary>
    public const int DefaultFanartTargetSizeKb = 300;

    /// <summary>
    /// Gets or sets a stable id for this mapping, same reasoning as
    /// <see cref="FolderTagMapping.Id"/>.
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gets or sets the absolute folder path this mapping applies to. Every
    /// supported image file found in the folder of each eligible item
    /// under this path, including all sub-folders, is in scope.
    /// </summary>
    public string FolderPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target file size, in kilobytes, each image is
    /// re-encoded toward - an image already at or under this size is left
    /// untouched. Quality is only traded away as far as actually needed to
    /// reach this size for each specific image.
    /// </summary>
    public int TargetSizeKb { get; set; } = 100;

    /// <summary>
    /// Gets or sets the target file size, in kilobytes, for fanart and other
    /// wide pictures: every picture that isn't taller than it is wide
    /// (fanart, backgrounds, episode thumbnails, banners). Posters and other
    /// tall pictures use <see cref="TargetSizeKb"/>. Busy fanart rarely gets
    /// down to a poster's size at full HD without looking worse, so it has
    /// its own, larger default; mappings saved before this setting existed
    /// get the default too.
    /// </summary>
    public int FanartTargetSizeKb { get; set; } = DefaultFanartTargetSizeKb;

    /// <summary>
    /// Gets or sets which artwork kinds to pull fresh from TMDB before
    /// resizing - a subset of <see cref="Services.ArtworkFetchService.SupportedFields"/>,
    /// empty by default (resize-only, this mapping's original behavior).
    /// Always overwrites when TMDB has an image for a selected
    /// kind, no gap-fill mode (unlike <see cref="FolderEnrichmentMapping.Overwrite"/>,
    /// there's no "only if missing" option here since replacing the
    /// existing file *is* the point). A freshly-pulled file is resized
    /// toward <see cref="TargetSizeKb"/> in the very same run - explicit
    /// follow-up direction: "if I apply a size then the downloads should
    /// also be processed to be resized".
    /// </summary>
    public List<string> ArtworkFields { get; set; } = new();

    /// <summary>
    /// Gets or sets whether the "Apply artwork" task runs this mapping once
    /// the next time it runs - cleared back to <see langword="false"/> once
    /// run, same pattern as <see cref="FolderEnrichmentMapping.PendingRun"/>.
    /// </summary>
    public bool PendingRun { get; set; }

    /// <summary>
    /// Gets or sets whether a recurring Scheduled Tasks trigger on "Apply
    /// image resize" should keep running this mapping every time it fires -
    /// <c>false</c> (default) means a schedule trigger never touches this
    /// row. Unlike <see cref="PendingRun"/>, this is <em>not</em> cleared
    /// after a run - same reasoning and explicit direction as
    /// <see cref="FolderTagMapping.ScheduledAction"/>'s own doc comment.
    /// Safe to leave on indefinitely: an image already at or under
    /// <see cref="TargetSizeKb"/> is simply skipped on every re-run, and a
    /// TMDB artwork pull just re-fetches (and re-overwrites with) whatever
    /// TMDB's current pick is each time, which is the point of leaving a
    /// mapping on schedule in the first place.
    /// </summary>
    public bool ScheduledRun { get; set; }

    /// <summary>
    /// Gets or sets when this mapping last actually ran, in UTC.
    /// </summary>
    public DateTime? LastRunAtUtc { get; set; }

    /// <summary>
    /// Gets or sets how many eligible items were found under the folder on
    /// the last run.
    /// </summary>
    public int LastRunItemsScanned { get; set; }

    /// <summary>
    /// Gets or sets how many distinct image files were actually re-encoded
    /// on the last run - already-small files and unsupported extensions
    /// don't count here.
    /// </summary>
    public int LastRunImagesResized { get; set; }

    /// <summary>
    /// Gets or sets how many artwork files were actually pulled fresh from
    /// TMDB on the last run - 0 whenever <see cref="ArtworkFields"/> was
    /// empty (resize-only run).
    /// </summary>
    public int LastRunArtworkPulled { get; set; }

    /// <summary>
    /// Gets or sets how many titles the last scheduled run did not fetch
    /// artwork for again, because it was fetched lately (NFO-16).
    /// </summary>
    public int LastRunItemsSkipped { get; set; }

    /// <summary>
    /// Gets or sets how many bytes were saved in total on the last run,
    /// across every image actually resized.
    /// </summary>
    public long LastRunBytesSaved { get; set; }

    /// <summary>
    /// Gets or sets how long the last run took, in seconds - re-encoding is
    /// CPU-bound per image, so this matters more here than for a purely
    /// local tag-sync run.
    /// </summary>
    public double LastRunDurationSeconds { get; set; }

    /// <summary>
    /// Gets or sets how the last run ended: <c>"Finished"</c>,
    /// <c>"Stopped"</c> (Stop on the plugin page or under Scheduled Tasks)
    /// or <c>"Failed"</c>. Empty for runs recorded by older versions, which
    /// only recorded finished runs. A run that was cut short keeps its time
    /// and duration but no counts.
    /// </summary>
    public string LastRunEnd { get; set; } = string.Empty;
}

/// <summary>
/// Plugin configuration: just the saved list of folder-to-tag mappings.
/// Everything else (browsing folders, listing existing tags, running a
/// mapping) is computed live against the library at request time, not
/// stored.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the saved folder-to-tag mappings.
    /// </summary>
    public List<FolderTagMapping> Mappings { get; set; } = new();

    /// <summary>
    /// Gets or sets the saved folder-to-enrichment mappings.
    /// </summary>
    public List<FolderEnrichmentMapping> EnrichmentMappings { get; set; } = new();

    /// <summary>
    /// Gets or sets the saved folder-to-image-resize mappings.
    /// </summary>
    public List<FolderImageResizeMapping> ImageResizeMappings { get; set; } = new();

    /// <summary>
    /// Gets or sets the admin's own TMDB v3 API key, used for every
    /// enrichment lookup (both the one-off "Enrich this NFO" action and
    /// saved <see cref="EnrichmentMappings"/> runs). Free to obtain from
    /// TMDB's own site - separate from any API key the Scrunchee app
    /// itself might have configured, since that's a different application
    /// with no shared credential store with this server-side plugin.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the tag most recently purged via the Danger zone - or
    /// empty if none has been purged yet. Set by
    /// <see cref="ScheduledTasks.PurgeTagTask"/> right after it finishes,
    /// alongside <see cref="LastPurgeAtUtc"/>, <see cref="LastPurgeItemsScanned"/>,
    /// and <see cref="LastPurgeItemsChanged"/> - the purge itself runs as a
    /// background task (see that task's own doc comment for why), so this
    /// is how the config page reports a result back once it's done.
    /// </summary>
    public string LastPurgeTagName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when the last Danger zone purge actually ran, in UTC.
    /// </summary>
    public DateTime? LastPurgeAtUtc { get; set; }

    /// <summary>
    /// Gets or sets how many items exist on the server, as of the last
    /// Danger zone purge.
    /// </summary>
    public int LastPurgeItemsScanned { get; set; }

    /// <summary>
    /// Gets or sets how many of those items actually had the tag removed.
    /// </summary>
    public int LastPurgeItemsChanged { get; set; }

    /// <summary>
    /// Gets or sets how many NFO files were patched to match on the last
    /// Danger zone purge (see <see cref="Services.NfoService"/>).
    /// </summary>
    public int LastPurgeNfoFilesUpdated { get; set; }

    /// <summary>
    /// Gets or sets how long the last Danger zone purge took, in seconds.
    /// </summary>
    public double LastPurgeDurationSeconds { get; set; }

    /// <summary>
    /// Gets or sets how the last purge ended: <c>"Finished"</c>,
    /// <c>"Stopped"</c> or <c>"Failed"</c>; empty for older versions.
    /// </summary>
    public string LastPurgeEnd { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether a newly-added library item should automatically
    /// be checked against every mapping's own scheduled flag (see e.g.
    /// <see cref="FolderTagMapping.ScheduledAction"/>) a short delay after
    /// Jellyfin creates it - off by default. Rather than only catching new items via a periodic
    /// Scheduled Tasks trigger (which has to rescan every item under a
    /// mapping's folder just to find the handful that are actually new),
    /// react directly to Jellyfin's own <c>ItemAdded</c> event - see
    /// <see cref="ScheduledTasks.ItemAddedWatcherService"/>.
    /// </summary>
    public bool ItemAddedTriggerEnabled { get; set; }

    /// <summary>
    /// Gets or sets how many seconds to wait after Jellyfin's
    /// <c>ItemAdded</c> event fires before actually processing that item:
    /// the event can fire before the
    /// item's NFO/metadata is fully ready (e.g. Jellyfin's own refresh, or
    /// a *arr tool writing its NFO, hasn't finished yet), so a short delay
    /// gives that time to settle rather than racing it. User-configurable
    /// rather than fixed, since how long that actually takes depends on the
    /// admin's own setup. Default 60.
    /// </summary>
    public int ItemAddedDelaySeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets the most recent new-item auto-processing results, newest
    /// first, capped at <see cref="MaxItemAddedActivityEntries"/>, instead of
    /// a live queue view
    /// (full detail already goes to Dashboard &gt; Logs via the same
    /// service, for anything beyond the last 10). Persisted (not purely
    /// in-memory) so it survives a page reload or a server restart.
    /// </summary>
    public List<ItemAddedLogEntry> RecentItemAddedActivity { get; set; } = new();

    /// <summary>
    /// How many <see cref="RecentItemAddedActivity"/> entries to keep.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public const int MaxItemAddedActivityEntries = 10;
}

/// <summary>
/// One record of what happened when a newly-added item was automatically
/// checked against the saved mappings' scheduled flags - see
/// <see cref="PluginConfiguration.RecentItemAddedActivity"/> and
/// <see cref="ScheduledTasks.ItemAddedWatcherService"/>.
/// </summary>
public class ItemAddedLogEntry
{
    /// <summary>
    /// Gets or sets the item's own display name.
    /// </summary>
    public string ItemName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item's path on disk, for an admin who wants to
    /// confirm exactly which item this was.
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when Jellyfin's <c>ItemAdded</c> event fired for this item, in UTC.
    /// </summary>
    public DateTime DetectedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets when this item was actually processed (after the
    /// configured delay), in UTC.
    /// </summary>
    public DateTime ProcessedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a human-readable summary of what happened - e.g. which
    /// mapping(s) matched and what each one did, or that nothing matched.
    /// </summary>
    public string Summary { get; set; } = string.Empty;
}
