using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Resolves a folder path to the library item it corresponds to and every
/// item under it, including the folder item itself when applicable -
/// shared by <see cref="TagSyncEngine"/> and <see cref="EnrichmentEngine"/>
/// so a fix to this (like the one below) only needs making once.
/// </summary>
public static class FolderItemWalker
{
    /// <summary>
    /// Real, taggable/enrichable media kinds - deliberately excludes
    /// organizational/container types (Folder, CollectionFolder, Genre,
    /// Person, ...). Required on any *unscoped* query (no <c>Parent</c>
    /// set): tracing Jellyfin's own query translation,
    /// <c>InternalItemsQuery.Recursive</c> only does anything when combined
    /// with a real <c>Parent</c> (it gets converted into TopParentIds/
    /// AncestorIds there) - with no Parent, it's a complete no-op, so an
    /// unscoped query with no type filter either returned nothing useful in
    /// practice. jf-scrunchee-plugin's own, proven-working <c>tags</c>
    /// endpoint always paired an unscoped Recursive query with an explicit
    /// <c>IncludeItemTypes</c> for exactly this reason - this list is that
    /// same fix, broadened past its Movie/Series-only scope to cover every
    /// kind this plugin might tag. A folder-scoped query (<see
    /// cref="GetItemsUnderFolder"/>, which does set <c>Parent</c>) doesn't
    /// need this for the query itself - Parent scoping works regardless -
    /// but still uses it to decide whether to include the folder item.
    /// </summary>
    public static readonly BaseItemKind[] TaggableItemKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Series,
        BaseItemKind.Season,
        BaseItemKind.Episode,
        BaseItemKind.MusicAlbum,
        BaseItemKind.MusicArtist,
        BaseItemKind.MusicVideo,
        BaseItemKind.Audio,
        BaseItemKind.AudioBook,
        BaseItemKind.Book,
        BaseItemKind.Video,
        BaseItemKind.BoxSet,
        BaseItemKind.Photo,
        BaseItemKind.PhotoAlbum,
    ];

    /// <summary>
    /// Resolves <paramref name="folderPath"/> to its library item and every
    /// item under it, recursively - including the folder item itself when
    /// it's a taggable/enrichable kind.
    ///
    /// <c>InternalItemsQuery { Parent, Recursive = true }</c> only returns
    /// *descendants* of folder, never folder itself - normally correct
    /// (folder is an organizational container like a library root), but a
    /// mapping commonly targets a Movie's or Series' own root folder
    /// directly, which IS itself a real taggable item (Jellyfin maps a
    /// show's folder straight onto its Series entity). Without adding the
    /// folder item back in when it is itself a taggable kind, a mapping on a
    /// show's folder would tag every episode but never the show's own
    /// tvshow.nfo.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="folderPath">Absolute folder path to resolve.</param>
    /// <returns>
    /// The resolved folder item (<see langword="null"/> only in the multi-
    /// root fallback below, where there's no single folder) and the full
    /// item list (the folder item included when applicable), or
    /// <see langword="null"/> altogether if the path doesn't resolve to
    /// anything Jellyfin knows about, directly or as an ancestor of any
    /// configured library location.
    /// </returns>
    public static (BaseItem? Folder, List<BaseItem> Items)? GetItemsUnderFolder(ILibraryManager libraryManager, string folderPath)
    {
        var folder = libraryManager.FindByPath(folderPath, true);
        if (folder is not null)
        {
            var items = libraryManager.GetItemList(new InternalItemsQuery { Parent = folder, Recursive = true }).ToList();

            if (TaggableItemKinds.Contains(folder.GetBaseItemKind()) && items.All(i => i.Id != folder.Id))
            {
                items.Insert(0, folder);
            }

            return (folder, items);
        }

        // folderPath didn't resolve directly: a mapping on a folder above
        // the library locations (e.g. /media above /media/Movies and
        // /media/TV) finds no item, because Jellyfin has no BaseItem of
        // its own for a plain ancestor folder that isn't itself a library
        // location. Falls back to finding every configured library
        // location that lives *under* folderPath and merging their
        // contents together, so "give it a folder above several libraries"
        // works the same way "give it one library's own folder" already
        // did. No single Folder to return for the UpdateItemsAsync "parent"
        // hint in this case - same null-parent precedent
        // TagSyncEngine.PurgeTagEverywhereAsync already uses for its own
        // whole-server, no-single-folder scope.
        var nestedRoots = LibraryPaths.GetLocations(libraryManager)
            .Where(loc => LibraryPaths.IsUnder(loc, folderPath))
            .ToList();

        if (nestedRoots.Count == 0)
        {
            return null;
        }

        var allItems = new List<BaseItem>();
        var seenIds = new HashSet<Guid>();
        foreach (var rootPath in nestedRoots)
        {
            var rootFolder = libraryManager.FindByPath(rootPath, true);
            if (rootFolder is null)
            {
                continue;
            }

            if (TaggableItemKinds.Contains(rootFolder.GetBaseItemKind()) && seenIds.Add(rootFolder.Id))
            {
                allItems.Add(rootFolder);
            }

            foreach (var item in libraryManager.GetItemList(new InternalItemsQuery { Parent = rootFolder, Recursive = true }))
            {
                if (seenIds.Add(item.Id))
                {
                    allItems.Add(item);
                }
            }
        }

        return (null, allItems);
    }
}
