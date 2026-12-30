using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The one place that actually walks a folder and mutates tags - shared by
/// the per-mapping admin endpoints (<see cref="Api.AdminController"/>) and
/// the bulk "run all mappings" scheduled task
/// (<see cref="ScheduledTasks.ApplyMappingsTask"/>), so both go through
/// identical add/skip/remove logic.
/// </summary>
public static class TagSyncEngine
{
    /// <summary>
    /// Applies or removes every tag in <paramref name="tagNames"/> across
    /// every media item under <paramref name="folderPath"/>, recursively -
    /// all of them together, as one unit (an item counts as "changed" if
    /// any one of them needed adding/removing on it). Idempotent either
    /// way: adding skips tags an item already has, removing skips tags it
    /// doesn't - so running the same mapping twice in a row is a no-op the
    /// second time.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="folderPath">Absolute folder path to walk, recursively.</param>
    /// <param name="tagNames">The tags to add or remove, together.</param>
    /// <param name="remove">
    /// <c>true</c> to strip these tags from items that have them; <c>false</c>
    /// to add them to items that don't.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// How many items were found under the folder, how many of those were
    /// actually changed in the DB (the rest already matched the target
    /// state), and how many had their NFO file patched to match (see
    /// <see cref="NfoService"/> - only Movie/Series/Episode items with an
    /// existing NFO file are eligible, so this is always &lt;= ItemsChanged).
    /// </returns>
    public static async Task<(int ItemsScanned, int ItemsChanged, int NfoFilesUpdated)> RunAsync(
        ILibraryManager libraryManager,
        string folderPath,
        IReadOnlyList<string> tagNames,
        bool remove,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        if (tagNames is null || tagNames.Count == 0)
        {
            return (0, 0, 0);
        }

        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, folderPath);
        if (resolved is null)
        {
            // Path doesn't resolve to anything Jellyfin knows about (moved,
            // renamed, or never scanned) - nothing to do, not an error the
            // caller needs to crash over.
            return (0, 0, 0);
        }

        var (folder, items) = resolved.Value;

        var changed = new List<BaseItem>();
        var nfoFilesUpdated = 0;
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = items[i];
            var (itemChanged, nfoChanged) = ApplyToItem(item, tagNames, remove, logger);
            if (itemChanged)
            {
                changed.Add(item);
            }

            if (nfoChanged)
            {
                nfoFilesUpdated++;
            }

            TaskProgress.Step(progress, i + 1, items.Count);
        }

        if (changed.Count > 0)
        {
            // One batched save (one DB transaction) rather than per-item.
            // folder is only null in FolderItemWalker's multi-root fallback
            // (folderPath was an ancestor of several library locations, not
            // one itself) - same null-parent precedent
            // PurgeTagEverywhereAsync already uses below for its own
            // whole-server, no-single-folder scope.
            await libraryManager.UpdateItemsAsync(changed, folder!, ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }

        return (items.Count, changed.Count, nfoFilesUpdated);
    }

    /// <summary>
    /// Strips <paramref name="tagName"/> from every item on the entire
    /// server that has it - not scoped to any mapping's folder. This is the
    /// "danger zone" action: unlike <see cref="RunAsync"/>, there's no
    /// folder to contain the blast radius, and no saved mapping is deleted
    /// or otherwise told about it - a mapping whose tags include this one
    /// will simply recreate it the next time that mapping's "Add" action
    /// runs, since tags aren't a first-class, deletable entity in Jellyfin
    /// (removing the last item's reference to one is the only way "delete a
    /// tag" can mean anything here).
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="tagName">The tag to remove everywhere.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="progress">Optional: how far through the items the run is, from 0 to 1, after each item.</param>
    /// <returns>
    /// How many items exist on the server, how many of those actually had
    /// the tag removed, and how many had their NFO file patched to match
    /// (see <see cref="NfoService"/>).
    /// </returns>
    public static async Task<(int ItemsScanned, int ItemsChanged, int NfoFilesUpdated)> PurgeTagEverywhereAsync(
        ILibraryManager libraryManager,
        string tagName,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);

        // No Parent/AncestorIds set - IncludeItemTypes is what actually
        // scopes this to real media (see FolderItemWalker.TaggableItemKinds'
        // own doc comment for why that's required on an unscoped query,
        // unlike RunAsync's folder-scoped one).
        var items = libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = FolderItemWalker.TaggableItemKinds,
            Recursive = true,
        });

        var changed = new List<BaseItem>();
        var nfoFilesUpdated = 0;
        var tagNames = new[] { tagName };
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = items[i];
            var (itemChanged, nfoChanged) = ApplyToItem(item, tagNames, remove: true, logger);
            if (itemChanged)
            {
                changed.Add(item);
            }

            if (nfoChanged)
            {
                nfoFilesUpdated++;
            }

            TaskProgress.Step(progress, i + 1, items.Count);
        }

        if (changed.Count > 0)
        {
            // No single folder to pass as "parent" - changed items can span
            // every library on the server, so there's no one Folder whose
            // cached Children/UserData would even need invalidating.
            await libraryManager.UpdateItemsAsync(changed, null!, ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }

        return (items.Count, changed.Count, nfoFilesUpdated);
    }

    /// <summary>
    /// Applies or removes <paramref name="tagNames"/> on exactly one item -
    /// the <see cref="ScheduledTasks.ItemAddedWatcherService"/> counterpart
    /// to <see cref="RunAsync"/>'s folder-wide walk, for when the caller
    /// already knows precisely which single item needs checking (a newly-
    /// added item) rather than needing to rescan a whole folder to find it.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="item">The single item to apply/remove the tag(s) on.</param>
    /// <param name="tagNames">The tags to add or remove, together.</param>
    /// <param name="remove"><c>true</c> to strip these tags; <c>false</c> to add them.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - same as <see cref="RunAsync"/>.</param>
    /// <returns>Whether the item's DB tags changed, and whether its NFO was patched to match.</returns>
    public static async Task<(bool ItemChanged, bool NfoChanged)> RunSingleItemAsync(
        ILibraryManager libraryManager,
        BaseItem item,
        IReadOnlyList<string> tagNames,
        bool remove,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        if (tagNames is null || tagNames.Count == 0)
        {
            return (false, false);
        }

        var (itemChanged, nfoChanged) = ApplyToItem(item, tagNames, remove, logger);
        if (itemChanged)
        {
            await libraryManager.UpdateItemsAsync([item], item.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }

        return (itemChanged, nfoChanged);
    }

    /// <summary>
    /// Applies the add/remove logic for every one of <paramref name="tagNames"/>
    /// against a single item's in-memory <see cref="BaseItem.Tags"/> (the
    /// caller is responsible for persisting via <see cref="ILibraryManager.UpdateItemsAsync"/>
    /// if <c>ItemChanged</c> comes back true) and patches its NFO to match -
    /// the one place both <see cref="RunAsync"/>/<see cref="PurgeTagEverywhereAsync"/>'s
    /// per-item loops and <see cref="RunSingleItemAsync"/> share this logic.
    /// </summary>
    private static (bool ItemChanged, bool NfoChanged) ApplyToItem(BaseItem item, IReadOnlyList<string> tagNames, bool remove, ILogger? logger)
    {
        var tags = (item.Tags ?? Array.Empty<string>()).ToList();
        var itemChanged = false;

        foreach (var tagName in tagNames)
        {
            var hasTag = tags.Contains(tagName, StringComparer.OrdinalIgnoreCase);
            if (remove && hasTag)
            {
                tags.RemoveAll(t => t.Equals(tagName, StringComparison.OrdinalIgnoreCase));
                itemChanged = true;
            }
            else if (!remove && !hasTag)
            {
                tags.Add(tagName);
                itemChanged = true;
            }
        }

        if (itemChanged)
        {
            item.Tags = tags.ToArray();
        }

        // Patched independent of itemChanged above - the NFO can genuinely
        // disagree with the DB (e.g. a previous run's NFO write failed, or
        // the DB tag was added some other way) even when the DB side itself
        // needs no change this time.
        var nfoChanged = NfoService.TrySyncTags(item, tagNames, remove, logger);
        return (itemChanged, nfoChanged);
    }
}
