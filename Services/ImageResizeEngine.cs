using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The folder-scoped counterpart to <see cref="ImageResizeService"/>'s
/// single-file resize - walks every item under a folder (same
/// <see cref="FolderItemWalker"/> <see cref="TagSyncEngine"/>/
/// <see cref="EnrichmentEngine"/> use), optionally pulls fresh artwork from
/// TMDB per item first (<see cref="ArtworkFetchService"/>), then resizes
/// every supported image file sitting directly in each item's own folder -
/// including whatever was just pulled, in the same pass, so a downloaded
/// file never needs a second run. Images aren't per-item the way NFO fields
/// are - a show's poster/fanart/season posters all live in the Series
/// item's own folder, not duplicated per Episode - so this tracks folders
/// already handled within a run and never processes the same directory
/// twice, even if several items (e.g. every Episode in a mixed folder)
/// share it.
///
/// Only movies, shows, seasons and episodes are touched
/// (<see cref="ArtworkItemKinds"/>), and never anything inside a home
/// videos and photos library (<see cref="GetSkippedLocations"/>): a mapping
/// on a folder above several libraries used to walk a photos library too
/// and recompress every photo in place, with no undo.
/// </summary>
public static class ImageResizeEngine
{
    /// <summary>
    /// The item kinds an artwork run looks at: movies, shows, seasons and
    /// episodes. Photos, home videos, music, books and plain folders are
    /// left alone.
    /// </summary>
    public static readonly BaseItemKind[] ArtworkItemKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Series,
        BaseItemKind.Season,
        BaseItemKind.Episode,
    ];

    /// <summary>
    /// Whether an artwork run leaves this library alone: home videos and
    /// photos libraries (Jellyfin's "Home Videos and Photos" type).
    /// </summary>
    /// <param name="library">A library, from <see cref="ILibraryManager.GetVirtualFolders()"/>.</param>
    /// <returns><see langword="true"/> when artwork runs skip it.</returns>
    public static bool IsSkippedLibrary(VirtualFolderInfo library) =>
        library.CollectionType == CollectionTypeOptions.homevideos;

    /// <summary>
    /// The folders of every library an artwork run leaves alone
    /// (<see cref="IsSkippedLibrary"/>).
    /// </summary>
    /// <param name="libraries">The server's libraries.</param>
    /// <returns>Their locations, without duplicates.</returns>
    public static List<string> GetSkippedLocations(IEnumerable<VirtualFolderInfo> libraries) =>
        libraries
            .Where(IsSkippedLibrary)
            .SelectMany(l => l.Locations ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Whether an artwork run may touch the pictures next to
    /// <paramref name="item"/>: it is a movie, show, season or episode, and
    /// its folder is not inside a skipped library.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="skippedLocations">From <see cref="GetSkippedLocations"/>.</param>
    /// <returns><see langword="true"/> when its artwork may be pulled and resized.</returns>
    public static bool IsArtworkItem(BaseItem item, IReadOnlyCollection<string> skippedLocations)
    {
        if (!ArtworkItemKinds.Contains(item.GetBaseItemKind()))
        {
            return false;
        }

        var directory = GetItemDirectory(item);
        return directory is not null && !skippedLocations.Any(loc => LibraryPaths.IsUnder(directory, loc));
    }

    /// <summary>
    /// Pulls (if requested) and resizes artwork for every eligible item
    /// under <paramref name="folderPath"/>, recursively.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="encoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="folderPath">Absolute folder path to walk, recursively.</param>
    /// <param name="posterTargetBytes">The target file size, in bytes, for posters and other tall pictures.</param>
    /// <param name="fanartTargetBytes">The target file size, in bytes, for fanart and other wide pictures.</param>
    /// <param name="httpClient">
    /// An <see cref="HttpClient"/> the caller owns, used only when
    /// <paramref name="artworkFields"/> is non-empty - pass null to skip
    /// artwork pulling entirely (resize-only, this engine's original
    /// behavior).
    /// </param>
    /// <param name="tmdbApiKey">The admin's own TMDB v3 API key - required alongside <paramref name="httpClient"/> for artwork pulling.</param>
    /// <param name="artworkFields">Which artwork kinds to pull fresh from TMDB before resizing - a subset of <see cref="ArtworkFetchService.SupportedFields"/>, or empty/null to skip pulling.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - threaded through to <see cref="ImageResizeService.TryResizeToTarget"/> and <see cref="ArtworkFetchService.TryFetchAsync"/>.</param>
    /// <param name="progress">Optional: how far through the run is, from 0 to 1, after each title in each pass (fetching, then shrinking).</param>
    /// <param name="memory">Optional: where titles whose artwork was fetched are remembered (<see cref="RunMemory"/>).</param>
    /// <param name="skipUnchanged">Skip the fetch for titles <paramref name="memory"/> says are done: scheduled runs only. Shrinking still looks at every title.</param>
    /// <returns>How many movies, shows, seasons and episodes were found under the folder (outside skipped libraries), how many artwork files were pulled fresh from TMDB, how many distinct image files were actually resized, how many bytes were saved in total, and how many titles' fetch was skipped as done.</returns>
    public static async Task<(int ItemsScanned, int ArtworkPulled, int ImagesResized, long BytesSaved, int ItemsSkipped)> RunAsync(
        ILibraryManager libraryManager,
        IImageEncoder encoder,
        string folderPath,
        long posterTargetBytes,
        long fanartTargetBytes,
        HttpClient? httpClient,
        string? tmdbApiKey,
        IReadOnlyList<string>? artworkFields,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        IProgress<double>? progress = null,
        RunMemory? memory = null,
        bool skipUnchanged = false)
    {
        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, folderPath);
        if (resolved is null)
        {
            return (0, 0, 0, 0, 0);
        }

        var skippedLocations = GetSkippedLocations(libraryManager.GetVirtualFolders());
        var items = resolved.Value.Items.Where(i => IsArtworkItem(i, skippedLocations)).ToList();
        var resized = 0;
        var artworkPulled = 0;
        long bytesSaved = 0;

        // Files already handled by the pull-and-resize step below, so the
        // directory scan further down doesn't resize (and double-count)
        // the same file twice.
        var alreadyHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var pullEnabled = httpClient is not null && !string.IsNullOrWhiteSpace(tmdbApiKey) && artworkFields is { Count: > 0 };
        var steps = (pullEnabled ? items.Count : 0) + items.Count;
        var stepsDone = 0;
        var skipped = 0;
        if (pullEnabled)
        {
            // NFO-16: original-size pictures (the width floors need them),
            // fetched again only for titles not done in the last 30 days,
            // fetched with other kinds, or whose fetched files are gone.
            var signature = RunMemory.ArtworkSignature(artworkFields!);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = DateTime.UtcNow;
                if (skipUnchanged && memory is not null && memory.IsDone(RunMemory.Artwork, item.Id, signature, null, now))
                {
                    skipped++;
                    TaskProgress.Step(progress, ++stepsDone, steps);
                    continue;
                }

                var (changed, _, written, retry) = await ArtworkFetchService
                    .TryFetchForRunAsync(item, httpClient!, tmdbApiKey!, artworkFields!, cancellationToken, logger)
                    .ConfigureAwait(false);
                if (changed)
                {
                    artworkPulled++;
                }

                if (!retry)
                {
                    memory?.Remember(RunMemory.Artwork, item.Id, signature, null, written, now);
                }

                foreach (var file in written)
                {
                    alreadyHandled.Add(file);
                    var (didResize, _, saved) = ImageResizeService.TryResizeToTarget(encoder, file, posterTargetBytes, fanartTargetBytes, logger);
                    if (didResize)
                    {
                        resized++;
                        bytesSaved += saved;
                    }
                }

                TaskProgress.Step(progress, ++stepsDone, steps);
            }
        }

        var processedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = GetItemDirectory(item);
            if (directory is not null && processedDirectories.Add(directory))
            {
                var (folderResized, folderSaved) = ShrinkPicturesIn(directory, alreadyHandled, encoder, posterTargetBytes, fanartTargetBytes, logger);
                resized += folderResized;
                bytesSaved += folderSaved;
            }

            TaskProgress.Step(progress, ++stepsDone, steps);
        }

        memory?.Save(DateTime.UtcNow, logger);
        return (items.Count, artworkPulled, resized, bytesSaved, skipped);
    }

    /// <summary>
    /// Shrinks every supported picture directly in <paramref name="directory"/>
    /// that is over its target, except those in <paramref name="alreadyHandled"/>.
    /// </summary>
    private static (int Resized, long BytesSaved) ShrinkPicturesIn(
        string directory,
        HashSet<string> alreadyHandled,
        IImageEncoder encoder,
        long posterTargetBytes,
        long fanartTargetBytes,
        ILogger? logger)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "Could not list {Directory} for image resizing.", directory);
            return (0, 0);
        }

        var resized = 0;
        long bytesSaved = 0;
        foreach (var file in files)
        {
            if (alreadyHandled.Contains(file)
                || !ImageResizeService.SupportedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var (didResize, _, saved) = ImageResizeService.TryResizeToTarget(encoder, file, posterTargetBytes, fanartTargetBytes, logger);
            if (didResize)
            {
                resized++;
                bytesSaved += saved;
            }
        }

        return (resized, bytesSaved);
    }

    /// <summary>
    /// Pulls (if requested) and resizes artwork for exactly one item - the
    /// <see cref="ScheduledTasks.ItemAddedWatcherService"/> counterpart to
    /// <see cref="RunAsync"/>'s folder-wide walk, for when the caller
    /// already knows precisely which single item needs checking (a newly-
    /// added item) rather than needing to rescan a whole folder to find it.
    /// Same pull-then-resize-what-was-just-pulled logic as <see cref="RunAsync"/>,
    /// just scoped to one item's own directory instead of iterating every
    /// item under a folder.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface, to find the libraries to skip.</param>
    /// <param name="encoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="item">The single item to pull/resize artwork for; anything but a movie, show, season or episode outside a skipped library is left alone.</param>
    /// <param name="posterTargetBytes">The target file size, in bytes, for posters and other tall pictures.</param>
    /// <param name="fanartTargetBytes">The target file size, in bytes, for fanart and other wide pictures.</param>
    /// <param name="httpClient">Same as <see cref="RunAsync"/> - null to skip artwork pulling.</param>
    /// <param name="tmdbApiKey">Same as <see cref="RunAsync"/>.</param>
    /// <param name="artworkFields">Same as <see cref="RunAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - same as <see cref="RunAsync"/>.</param>
    /// <returns>How many artwork files were pulled fresh from TMDB, how many distinct image files were actually resized, and how many bytes were saved in total.</returns>
    public static async Task<(int ArtworkPulled, int ImagesResized, long BytesSaved)> RunSingleItemAsync(
        ILibraryManager libraryManager,
        IImageEncoder encoder,
        BaseItem item,
        long posterTargetBytes,
        long fanartTargetBytes,
        HttpClient? httpClient,
        string? tmdbApiKey,
        IReadOnlyList<string>? artworkFields,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        if (!IsArtworkItem(item, GetSkippedLocations(libraryManager.GetVirtualFolders())))
        {
            return (0, 0, 0);
        }

        var resized = 0;
        var artworkPulled = 0;
        long bytesSaved = 0;
        var alreadyHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var pullEnabled = httpClient is not null && !string.IsNullOrWhiteSpace(tmdbApiKey) && artworkFields is { Count: > 0 };
        if (pullEnabled)
        {
            var (changed, _, written) = await ArtworkFetchService
                .TryFetchAsync(item, httpClient!, tmdbApiKey!, artworkFields!, cancellationToken, logger)
                .ConfigureAwait(false);
            if (changed)
            {
                artworkPulled++;
            }

            foreach (var file in written)
            {
                alreadyHandled.Add(file);
                var (didResize, _, saved) = ImageResizeService.TryResizeToTarget(encoder, file, posterTargetBytes, fanartTargetBytes, logger);
                if (didResize)
                {
                    resized++;
                    bytesSaved += saved;
                }
            }
        }

        var directory = GetItemDirectory(item);
        if (directory is not null)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory);
            }
            catch (IOException ex)
            {
                logger?.LogWarning(ex, "Could not list {Directory} for image resizing.", directory);
                files = [];
            }

            foreach (var file in files)
            {
                if (alreadyHandled.Contains(file) || !ImageResizeService.SupportedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var (didResize, _, saved) = ImageResizeService.TryResizeToTarget(encoder, file, posterTargetBytes, fanartTargetBytes, logger);
                if (didResize)
                {
                    resized++;
                    bytesSaved += saved;
                }
            }
        }

        return (artworkPulled, resized, bytesSaved);
    }

    /// <summary>
    /// The folder an item's artwork sits in: a show's or season's own
    /// folder, the folder a movie or episode file is in, or a DVD or
    /// Blu-ray rip's own folder.
    /// </summary>
    internal static string? GetItemDirectory(BaseItem item)
    {
        if (string.IsNullOrEmpty(item.Path))
        {
            return null;
        }

        // Jellyfin's own idea of the item's folder: a DVD or Blu-ray rip's
        // own folder, not the folder it sits in.
        return item.ContainingFolderPath;
    }
}
