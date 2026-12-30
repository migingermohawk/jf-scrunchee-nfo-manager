using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The folder-scoped counterpart to <see cref="TmdbEnrichmentService"/>'s
/// single-item enrichment - walks every item under a folder (via the same
/// <see cref="FolderItemWalker"/> <see cref="TagSyncEngine"/> uses, so the
/// root-folder-inclusion fix applies here too) and enriches each one.
/// Shared by the per-mapping admin endpoint and
/// <see cref="ScheduledTasks.ApplyEnrichmentTask"/>, same split as
/// <see cref="TagSyncEngine"/>/<see cref="ScheduledTasks.ApplyMappingsTask"/>.
/// </summary>
public static class EnrichmentEngine
{
    /// <summary>
    /// Enriches every eligible (Movie/Series with an existing NFO) item
    /// under <paramref name="folderPath"/>, recursively.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="httpClient">An <see cref="HttpClient"/> the caller owns.</param>
    /// <param name="folderPath">Absolute folder path to walk, recursively.</param>
    /// <param name="apiKey">The admin's own TMDB v3 API key.</param>
    /// <param name="fields">Which fields to consider - a subset of <see cref="TmdbEnrichmentService.SupportedFields"/>.</param>
    /// <param name="overwrite">See <see cref="TmdbEnrichmentService.TryEnrichAsync"/>'s own doc comment.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - threaded through to <see cref="TmdbEnrichmentService.TryEnrichAsync"/>.</param>
    /// <param name="progress">Optional: how far through the titles the run is, from 0 to 1, after each title.</param>
    /// <param name="memory">Optional: where finished titles are remembered (<see cref="RunMemory"/>).</param>
    /// <param name="skipUnchanged">Skip titles <paramref name="memory"/> says are done and unchanged: scheduled runs only.</param>
    /// <returns>
    /// How many items were found under the folder, and how many of those
    /// actually had at least one field filled in (items that already had
    /// every requested field populated and <paramref name="overwrite"/> was
    /// false, or weren't a supported kind, don't count here).
    /// </returns>
    public static async Task<(int ItemsScanned, int ItemsEnriched, int ItemsSkipped)> RunAsync(
        ILibraryManager libraryManager,
        HttpClient httpClient,
        string folderPath,
        string apiKey,
        IReadOnlyList<string> fields,
        bool overwrite,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        IProgress<double>? progress = null,
        RunMemory? memory = null,
        bool skipUnchanged = false)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || fields.Count == 0)
        {
            return (0, 0, 0);
        }

        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, folderPath);
        if (resolved is null)
        {
            return (0, 0, 0);
        }

        var (_, items) = resolved.Value;
        var signature = RunMemory.EnrichmentSignature(fields, overwrite);
        var enriched = 0;
        var skipped = 0;
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];

            // NFO-16: only movies and shows are enriched; for them, a title
            // whose NFO is as the last run left it is skipped on a scheduled
            // run (one TMDB call saved per title).
            var nfoPath = memory is not null && item is Movie or Series ? NfoService.ResolveExistingNfoPath(item) : null;
            var now = DateTime.UtcNow;
            if (skipUnchanged && nfoPath is not null
                && memory!.IsDone(RunMemory.Enrichment, item.Id, signature, File.GetLastWriteTimeUtc(nfoPath), now))
            {
                skipped++;
                TaskProgress.Step(progress, i + 1, items.Count);
                continue;
            }

            var (itemEnriched, _, retry) = await TmdbEnrichmentService
                .TryEnrichForRunAsync(libraryManager, item, httpClient, apiKey, fields, overwrite, cancellationToken, logger)
                .ConfigureAwait(false);
            if (itemEnriched)
            {
                enriched++;
            }

            if (nfoPath is not null && !retry && File.Exists(nfoPath))
            {
                memory!.Remember(RunMemory.Enrichment, item.Id, signature, File.GetLastWriteTimeUtc(nfoPath), null, now);
            }

            TaskProgress.Step(progress, i + 1, items.Count);
        }

        memory?.Save(DateTime.UtcNow, logger);
        return (items.Count, enriched, skipped);
    }
}
