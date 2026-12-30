using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Api;

/// <summary>
/// Everything the config page needs: browsing folders, looking up existing
/// tags, and managing/running the saved mappings. Admin-only throughout -
/// same reasoning as jf-scrunchee-plugin's own LibraryAdminController, this
/// reads (and bulk-edits) the server's own library directly via
/// <see cref="ILibraryManager"/>, never over HTTP.
/// </summary>
[ApiController]
[Route("ScrunchNfoManager/v1/admin")]
[Produces("application/json")]
[Authorize(Policy = Policies.RequiresElevation)]
public class AdminController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IImageEncoder _imageEncoder;
    private readonly ILogger<AdminController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminController"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="taskManager">Instance of the <see cref="ITaskManager"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="imageEncoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{AdminController}"/> interface.</param>
    public AdminController(
        ILibraryManager libraryManager,
        ITaskManager taskManager,
        IHttpClientFactory httpClientFactory,
        IImageEncoder imageEncoder,
        ILogger<AdminController> logger)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _httpClientFactory = httpClientFactory;
        _imageEncoder = imageEncoder;
        _logger = logger;
    }

    /// <summary>
    /// Returns every distinct tag currently used anywhere in this Jellyfin
    /// instance's library, sorted case-insensitively - backs the config
    /// page's tag typeahead. Typing a tag that isn't in this list is still
    /// fine; tags aren't a first-class entity in Jellyfin, so a brand new
    /// one is simply created the moment it's first assigned to an item.
    /// </summary>
    /// <returns>The distinct tag list.</returns>
    [HttpGet("tags")]
    public ActionResult<List<string>> GetTags()
    {
        // IncludeItemTypes matters here even though this query is
        // otherwise unscoped - see FolderItemWalker.TaggableItemKinds' doc
        // comment for why an unscoped Recursive query needs it (Recursive
        // alone only does anything when paired with a real Parent).
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = FolderItemWalker.TaggableItemKinds,
            Recursive = true,
        });
        var tags = items
            .SelectMany(i => i.Tags ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return tags;
    }

    /// <summary>
    /// Lists sub-directories of <paramref name="path"/> for the config
    /// page's folder picker, one level at a time. An empty path starts from
    /// <see cref="LibraryPaths.FindCommonRoot"/>, the deepest folder shared
    /// by every library location (e.g. <c>/media</c>), or lists the library
    /// locations themselves when they share none. Only library folders and
    /// the folders leading down to them are listed; files only inside a
    /// library.
    /// </summary>
    /// <param name="path">The folder to list children of; empty for the starting point.</param>
    /// <param name="includeFiles">
    /// Also return files directly inside <paramref name="path"/>, not just
    /// sub-folders - needed for the NFO inspector specifically: an
    /// episode's NFO sits next to its video *file* inside the season
    /// folder, not in a subfolder of its own, so there's otherwise no way
    /// to ever reach it through a folders-only picker. The mapping forms'
    /// folder picker never passes this - a mapping always targets a
    /// folder, so files there would just be noise.
    /// </param>
    /// <returns>The resolved folder actually listed (<see langword="null"/> in the raw-locations fallback), its child folder paths, and (only when requested) its direct files, each sorted.</returns>
    [HttpGet("browse")]
    public ActionResult<BrowseResult> Browse([FromQuery] string? path, [FromQuery] bool includeFiles = false)
    {
        try
        {
            var rawLocations = LibraryPaths.GetLocations(_libraryManager);

            if (string.IsNullOrWhiteSpace(path))
            {
                var commonRoot = LibraryPaths.FindCommonRoot(rawLocations);
                if (commonRoot is null)
                {
                    // No single sensible folder to start from (e.g. library
                    // locations live on unrelated drives/mounts) - fall back
                    // to listing them individually.
                    return new BrowseResult(null, rawLocations, new List<string>(), new List<BrowseLibrary>());
                }

                path = commonRoot;
            }

            if (!LibraryPaths.TryGetFullPath(path, out path))
            {
                return BadRequest(NotALibraryFolder);
            }

            var insideLibrary = rawLocations.Any(loc => LibraryPaths.IsUnder(path, loc));
            if (!insideLibrary && !LibraryPaths.IsAboveLibrary(path, rawLocations))
            {
                return BadRequest(NotALibraryFolder);
            }

            if (!Directory.Exists(path))
            {
                return NotFound();
            }

            // Above a library, only show the folders that lead into one.
            var children = Directory.GetDirectories(path)
                .Where(c => insideLibrary || rawLocations.Any(loc => LibraryPaths.IsUnder(c, loc) || LibraryPaths.IsUnder(loc, c)))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var files = includeFiles && insideLibrary
                ? Directory.GetFiles(path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
            var libraries = LibraryPaths.LibrariesCovering(path, _libraryManager.GetVirtualFolders())
                .Select(l => new BrowseLibrary(l.Name, ImageResizeEngine.IsSkippedLibrary(l)))
                .ToList();
            return new BrowseResult(path, children, files, libraries);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (IOException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Reads back the NFO file for the Movie or Series at <paramref name="path"/>
    /// (the same folder picker "browse"/mapping forms use) - backs the
    /// config page's "Read NFO" tool.
    /// </summary>
    /// <param name="path">
    /// The folder path (Movie/Series) or video file path (Episode) - as
    /// Jellyfin sees it - to read the NFO for. An episode's NFO sits next
    /// to its video file, not in a folder of its own, so this accepts
    /// either, detected by whether <paramref name="path"/> is itself a
    /// directory or a file on disk.
    /// </param>
    /// <returns>The resolved NFO path and its raw contents.</returns>
    [HttpGet("nfo-preview")]
    public ActionResult<NfoPreviewResponse> GetNfoPreview([FromQuery] string path)
    {
        var (item, error) = ResolveNfoItem(path);
        if (item is null)
        {
            return error!;
        }

        var nfoPath = NfoService.ResolveExistingNfoPath(item);
        if (nfoPath is null)
        {
            return NotFound("No NFO file found for that item (unsupported item kind, or none exists on disk yet).");
        }

        var raw = NfoService.TryReadRaw(item);
        if (raw is null)
        {
            return NotFound("The NFO file exists but could not be read.");
        }

        return new NfoPreviewResponse(item.Id, item.Name ?? string.Empty, nfoPath, raw);
    }

    /// <summary>
    /// Overwrites the NFO file at <paramref name="path"/> with admin-edited
    /// content - the plugin page's Save button in the NFO inspector.
    /// Validates the submitted text is well-formed XML before writing
    /// anything (see <see cref="NfoService.TryWriteRaw"/>) - a bad edit
    /// returns 400 with the parse error instead of corrupting the file.
    /// Only ever overwrites an NFO that already exists, same as every other
    /// NFO operation in this plugin.
    /// </summary>
    /// <param name="request">The item and NFO file <see cref="GetNfoPreview"/> returned, plus the new raw content.</param>
    /// <returns>
    /// A small JSON body confirming the write, not 204 - the config page's
    /// ajaxPost helper forces <c>dataType: 'json'</c> (matching every other
    /// POST endpoint here, which all return real JSON bodies), and an empty
    /// 204 body fails to parse as JSON client-side, which looks exactly
    /// like a failed save even though the file was written successfully.
    /// </returns>
    [HttpPost("nfo-save")]
    public ActionResult<NfoSaveResponse> SaveNfo([FromBody] NfoSaveRequest request)
    {
        // Bound to the item and file that were read, never to whatever the
        // path field says now: browsing to another title after reading one
        // must not write the first one's text into the second's NFO.
        var item = request.ItemId == Guid.Empty ? null : _libraryManager.GetItemById(request.ItemId);
        if (item is null)
        {
            return NotFound("That title is no longer in the library. Read the NFO again.");
        }

        var nfoPath = NfoService.ResolveExistingNfoPath(item);
        if (nfoPath is null)
        {
            return NotFound("That title has no NFO file any more. Read it again.");
        }

        if (!string.Equals(nfoPath, request.NfoPath, StringComparison.Ordinal))
        {
            return Conflict("This is not the NFO file that was read. Read it again before saving.");
        }

        if (!LibraryPaths.TryResolveInsideLibrary(nfoPath, LibraryPaths.GetLocations(_libraryManager), out _))
        {
            return BadRequest(NotInsideLibrary);
        }

        var failureReason = NfoService.TryWriteRaw(item, request.Raw ?? string.Empty, _logger);
        if (failureReason is not null)
        {
            return BadRequest(failureReason);
        }

        return new NfoSaveResponse(nfoPath);
    }

    /// <summary>
    /// Shared by <see cref="GetNfoPreview"/> and <see cref="SaveNfo"/>:
    /// resolves a folder-or-file path to the library item at it.
    /// </summary>
    /// <param name="path">The folder or file path to resolve.</param>
    /// <returns>The resolved item, or (null, an appropriate error result) if it couldn't be.</returns>
    private (BaseItem? Item, ActionResult? Error) ResolveNfoItem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, BadRequest("A folder or file path is required."));
        }

        if (!LibraryPaths.TryResolveInsideLibrary(path, LibraryPaths.GetLocations(_libraryManager), out path))
        {
            return (null, BadRequest(NotInsideLibrary));
        }

        var isFolder = Directory.Exists(path);
        if (!isFolder && !System.IO.File.Exists(path))
        {
            return (null, NotFound("Nothing exists at that path."));
        }

        var item = _libraryManager.FindByPath(path, isFolder);
        if (isFolder && item is not (Series or Movie or Episode))
        {
            item = FindMovieInFolder(path) ?? item;
        }

        if (item is null)
        {
            return (null, NotFound("No library item found at that path."));
        }

        return (item, null);
    }

    /// <summary>
    /// The movie a folder holds. Jellyfin keeps no item for a movie's own
    /// folder: the movie's item is its video file, or, for a DVD or Blu-ray
    /// rip, the folder taken as a video.
    /// </summary>
    private Movie? FindMovieInFolder(string folder)
    {
        if (_libraryManager.FindByPath(folder, false) is Movie disc)
        {
            return disc;
        }

        try
        {
            return Directory.GetFiles(folder)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => _libraryManager.FindByPath(f, false))
                .OfType<Movie>()
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gets or sets the admin's TMDB v3 API key, used for every enrichment
    /// lookup - the TMDB API key field under Settings on the plugin page.
    /// </summary>
    /// <returns>Whether a key is set; the key itself is never sent back.</returns>
    [HttpGet("settings")]
    public ActionResult<PluginSettingsResponse> GetSettings()
    {
        return new PluginSettingsResponse(!string.IsNullOrWhiteSpace(Plugin.Instance!.Configuration.TmdbApiKey));
    }

    /// <summary>
    /// Saves the admin's TMDB API key. The key is write-only: a blank key
    /// keeps the saved one, <see cref="PluginSettingsRequest.ClearTmdbApiKey"/>
    /// removes it.
    /// </summary>
    /// <param name="request">The new key, or blank to keep the saved one.</param>
    /// <returns>Whether a key is set now.</returns>
    [HttpPost("settings")]
    public ActionResult<PluginSettingsResponse> SaveSettings([FromBody] PluginSettingsRequest request)
    {
        var config = Plugin.Instance!.Configuration;
        if (request.ClearTmdbApiKey)
        {
            config.TmdbApiKey = string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(request.TmdbApiKey))
        {
            config.TmdbApiKey = request.TmdbApiKey.Trim();
        }

        Plugin.Instance.SaveConfiguration();
        return new PluginSettingsResponse(!string.IsNullOrWhiteSpace(config.TmdbApiKey));
    }

    /// <summary>
    /// Asks TMDB whether a key works: the key just typed, or the saved one
    /// when the field is blank. Nothing is saved.
    /// </summary>
    /// <param name="request">The key to test, or blank for the saved one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the key works, and a plain answer.</returns>
    [HttpPost("settings/tmdb-test")]
    public async Task<ActionResult<KeyTestResponse>> TestTmdbKey([FromBody] KeyTestRequest request, CancellationToken cancellationToken)
    {
        var key = string.IsNullOrWhiteSpace(request.TmdbApiKey) ? Plugin.Instance!.Configuration.TmdbApiKey : request.TmdbApiKey;
        using var httpClient = _httpClientFactory.CreateClient();
        var (ok, message) = await TmdbHttp.TestKeyAsync(httpClient, key, cancellationToken).ConfigureAwait(false);
        return new KeyTestResponse(ok, message);
    }

    /// <summary>
    /// Gets the new-item auto-processing settings - "Process new items
    /// automatically" and its delay under Settings on the plugin page.
    /// </summary>
    /// <returns>The currently saved settings.</returns>
    [HttpGet("item-added-settings")]
    public ActionResult<ItemAddedSettingsResponse> GetItemAddedSettings()
    {
        var config = Plugin.Instance!.Configuration;
        return new ItemAddedSettingsResponse(config.ItemAddedTriggerEnabled, config.ItemAddedDelaySeconds);
    }

    /// <summary>
    /// Saves the new-item auto-processing settings - see
    /// <see cref="ScheduledTasks.ItemAddedWatcherService"/> for how they're used.
    /// </summary>
    /// <param name="request">Whether it's enabled, and the delay in seconds.</param>
    /// <returns>The saved settings.</returns>
    [HttpPost("item-added-settings")]
    public ActionResult<ItemAddedSettingsResponse> SaveItemAddedSettings([FromBody] ItemAddedSettingsResponse request)
    {
        if (request.DelaySeconds < 0)
        {
            return BadRequest("Delay must be zero or greater.");
        }

        var config = Plugin.Instance!.Configuration;
        config.ItemAddedTriggerEnabled = request.Enabled;
        config.ItemAddedDelaySeconds = request.DelaySeconds;
        Plugin.Instance.SaveConfiguration();
        return new ItemAddedSettingsResponse(config.ItemAddedTriggerEnabled, config.ItemAddedDelaySeconds);
    }

    /// <summary>
    /// Returns the most recent new-item auto-processing results, newest
    /// first - see <see cref="Configuration.PluginConfiguration.RecentItemAddedActivity"/>.
    /// </summary>
    /// <returns>Up to the last <see cref="Configuration.PluginConfiguration.MaxItemAddedActivityEntries"/> entries.</returns>
    [HttpGet("item-added-activity")]
    public ActionResult<List<ItemAddedLogEntry>> GetItemAddedActivity()
    {
        return Plugin.Instance!.Configuration.RecentItemAddedActivity;
    }

    /// <summary>
    /// Enriches a single item's NFO from TMDB - the Enrichment area's
    /// "One title" action, as opposed to a saved folder mapping. Only fills in fields that are both requested and currently
    /// empty in the NFO - see <see cref="TmdbEnrichmentService"/>'s own doc
    /// comment for the full contract (Movie/Series only, never invents a
    /// field TMDB doesn't have, never overwrites an existing value).
    /// </summary>
    /// <param name="request">The same path <see cref="GetNfoPreview"/> accepts, plus which fields to consider.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the NFO was actually changed.</returns>
    [HttpPost("enrich-one")]
    public async Task<ActionResult<EnrichOneResponse>> EnrichOne([FromBody] EnrichOneRequest request, CancellationToken cancellationToken)
    {
        var apiKey = Plugin.Instance!.Configuration.TmdbApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return BadRequest(NoTmdbKey);
        }

        var (item, error) = ResolveNfoItem(request.Path);
        if (item is null)
        {
            return error!;
        }

        var fields = (request.Fields ?? new List<string>())
            .Where(f => TmdbEnrichmentService.SupportedFields.Contains(f))
            .ToList();
        if (fields.Count == 0)
        {
            return BadRequest("Select at least one field to enrich.");
        }

        using var httpClient = _httpClientFactory.CreateClient();
        var (enriched, reason) = await TmdbEnrichmentService
            .TryEnrichAsync(_libraryManager, item, httpClient, apiKey, fields, request.Overwrite, cancellationToken, _logger)
            .ConfigureAwait(false);

        return new EnrichOneResponse(enriched, reason);
    }

    /// <summary>
    /// Returns the currently saved enrichment mappings.
    /// </summary>
    /// <returns>The saved enrichment mappings.</returns>
    [HttpGet("enrichment-mappings")]
    public ActionResult<List<FolderEnrichmentMapping>> GetEnrichmentMappings()
    {
        return Plugin.Instance!.Configuration.EnrichmentMappings;
    }

    /// <summary>
    /// Adds a new folder-to-enrichment mapping. Purely a config-save, same
    /// as <see cref="AddMapping"/> - nothing touches any NFO until the
    /// mapping runs (Run now, or the "Apply enrichment" scheduled task).
    /// </summary>
    /// <param name="request">The folder path and fields to enrich.</param>
    /// <returns>The saved mapping, including its generated id.</returns>
    [HttpPost("enrichment-mappings")]
    public ActionResult<FolderEnrichmentMapping> AddEnrichmentMapping([FromBody] EnrichmentMappingRequest request)
    {
        var fields = NormalizeFields(request.Fields);
        if (string.IsNullOrWhiteSpace(request.FolderPath) || fields.Count == 0)
        {
            return BadRequest("A folder path and at least one field are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        var mapping = new FolderEnrichmentMapping
        {
            FolderPath = request.FolderPath.Trim(),
            Fields = fields,
            Overwrite = request.Overwrite,
            ScheduledRun = request.ScheduledRun ?? false,
        };
        Plugin.Instance!.Configuration.EnrichmentMappings.Add(mapping);
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Changes an existing enrichment mapping's folder path and/or fields -
    /// same reasoning as <see cref="EditMapping"/>, resets its "Last run"
    /// summary since it described the old folder/fields.
    /// </summary>
    /// <param name="id">The mapping id to edit.</param>
    /// <param name="request">The new folder path and fields.</param>
    /// <returns>The updated mapping.</returns>
    [HttpPut("enrichment-mappings/{id}")]
    public ActionResult<FolderEnrichmentMapping> EditEnrichmentMapping([FromRoute] string id, [FromBody] EnrichmentMappingRequest request)
    {
        var mapping = Plugin.Instance!.Configuration.EnrichmentMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        var fields = NormalizeFields(request.Fields);
        if (string.IsNullOrWhiteSpace(request.FolderPath) || fields.Count == 0)
        {
            return BadRequest("A folder path and at least one field are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        mapping.FolderPath = request.FolderPath.Trim();
        mapping.Fields = fields;
        mapping.Overwrite = request.Overwrite;
        mapping.ScheduledRun = request.ScheduledRun ?? mapping.ScheduledRun;
        mapping.LastRunAtUtc = null;
        mapping.LastRunItemsScanned = 0;
        mapping.LastRunItemsEnriched = 0;
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Removes a saved enrichment mapping. Only deletes the saved rule -
    /// never touches any NFO on its own (unlike a tag mapping's
    /// <paramref name="alsoRemoveTag"/>-equivalent, there's no sensible
    /// "un-enrich" action, since enrichment only ever fills gaps and never
    /// records what it overwrote).
    /// </summary>
    /// <param name="id">The mapping id to delete.</param>
    /// <returns>No content on success.</returns>
    [HttpDelete("enrichment-mappings/{id}")]
    public ActionResult DeleteEnrichmentMapping([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.EnrichmentMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        Plugin.Instance.Configuration.EnrichmentMappings.Remove(mapping);
        Plugin.Instance.SaveConfiguration();
        return NoContent();
    }

    /// <summary>
    /// Pulls fresh artwork from TMDB (when <paramref name="request"/> asks
    /// for any) and/or resizes every supported image file in a single
    /// item's own folder - the Artwork area's "One title" action, as
    /// opposed to a saved folder mapping. Same
    /// single-item-vs-recursive split as <see cref="EnrichOne"/>/
    /// enrichment mappings. Refused inside a home videos and photos
    /// library, which artwork runs always leave alone.
    /// </summary>
    /// <param name="request">The same path <see cref="GetNfoPreview"/> accepts, plus which artwork to pull and the target size in KB.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many artwork files were pulled, how many image files were resized, and the total bytes saved.</returns>
    [HttpPost("resize-one")]
    public async Task<ActionResult<ResizeOneResponse>> ResizeOne([FromBody] ResizeOneRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            return BadRequest("A folder or file path is required.");
        }

        var fanartTargetKb = request.FanartTargetSizeKb ?? FolderImageResizeMapping.DefaultFanartTargetSizeKb;
        if (request.TargetSizeKb <= 0 || fanartTargetKb <= 0)
        {
            return BadRequest("Target sizes must be greater than zero.");
        }

        if (!LibraryPaths.TryResolveInsideLibrary(request.Path, LibraryPaths.GetLocations(_libraryManager), out var fullPath))
        {
            return BadRequest(NotInsideLibrary);
        }

        if (ImageResizeEngine.GetSkippedLocations(_libraryManager.GetVirtualFolders()).Any(loc => LibraryPaths.IsUnder(fullPath, loc)))
        {
            return BadRequest(InSkippedLibrary);
        }

        var isFolder = Directory.Exists(fullPath);
        var directory = isFolder ? fullPath : Path.GetDirectoryName(fullPath);
        if (directory is null || !Directory.Exists(directory))
        {
            return NotFound("Nothing exists at that path.");
        }

        var artworkFields = (request.ArtworkFields ?? new List<string>())
            .Where(f => ArtworkFetchService.SupportedFields.Contains(f))
            .ToList();
        var pulled = 0;
        var alreadyHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reasons = new List<string>();

        if (artworkFields.Count > 0)
        {
            var apiKey = Plugin.Instance!.Configuration.TmdbApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return BadRequest(NoTmdbKey);
            }

            var (item, error) = ResolveNfoItem(fullPath);
            if (item is null)
            {
                return error!;
            }

            using var httpClient = _httpClientFactory.CreateClient();
            var (changed, reason, written) = await ArtworkFetchService
                .TryFetchAsync(item, httpClient, apiKey, artworkFields, cancellationToken, _logger)
                .ConfigureAwait(false);
            reasons.Add(reason);
            if (changed)
            {
                pulled++;
            }

            foreach (var file in written)
            {
                alreadyHandled.Add(file);
            }
        }

        var resized = 0;
        long bytesSaved = 0;
        foreach (var file in Directory.GetFiles(directory))
        {
            if (!ImageResizeService.SupportedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var (didResize, reason, saved) = ImageResizeService.TryResizeToTarget(_imageEncoder, file, request.TargetSizeKb * 1024L, fanartTargetKb * 1024L, _logger);
            if (!alreadyHandled.Contains(file))
            {
                reasons.Add($"{Path.GetFileName(file)}: {reason}");
            }

            if (didResize)
            {
                resized++;
                bytesSaved += saved;
            }
        }

        return new ResizeOneResponse(pulled, resized, bytesSaved, string.Join(" ", reasons), reasons);
    }

    /// <summary>
    /// Returns the currently saved image-resize mappings.
    /// </summary>
    /// <returns>The saved image-resize mappings.</returns>
    [HttpGet("image-resize-mappings")]
    public ActionResult<List<FolderImageResizeMapping>> GetImageResizeMappings()
    {
        return Plugin.Instance!.Configuration.ImageResizeMappings;
    }

    /// <summary>
    /// Adds a new folder-to-image-resize mapping. Purely a config-save -
    /// nothing touches any image file until the mapping runs (Run now, or
    /// the "Apply artwork" scheduled task).
    /// </summary>
    /// <param name="request">The folder path and target size.</param>
    /// <returns>The saved mapping, including its generated id.</returns>
    [HttpPost("image-resize-mappings")]
    public ActionResult<FolderImageResizeMapping> AddImageResizeMapping([FromBody] ImageResizeMappingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FolderPath) || request.TargetSizeKb <= 0 || request.FanartTargetSizeKb is <= 0)
        {
            return BadRequest("A folder path and target sizes greater than zero are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        var mapping = new FolderImageResizeMapping
        {
            FolderPath = request.FolderPath.Trim(),
            TargetSizeKb = request.TargetSizeKb,
            FanartTargetSizeKb = request.FanartTargetSizeKb ?? FolderImageResizeMapping.DefaultFanartTargetSizeKb,
            ArtworkFields = NormalizeArtworkFields(request.ArtworkFields),
            ScheduledRun = request.ScheduledRun ?? false,
        };
        Plugin.Instance!.Configuration.ImageResizeMappings.Add(mapping);
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Changes an existing image-resize mapping's folder path and/or
    /// target size - same reasoning as <see cref="EditEnrichmentMapping"/>,
    /// resets its "Last run" summary since it described the old folder/target.
    /// </summary>
    /// <param name="id">The mapping id to edit.</param>
    /// <param name="request">The new folder path and target size.</param>
    /// <returns>The updated mapping.</returns>
    [HttpPut("image-resize-mappings/{id}")]
    public ActionResult<FolderImageResizeMapping> EditImageResizeMapping([FromRoute] string id, [FromBody] ImageResizeMappingRequest request)
    {
        var mapping = Plugin.Instance!.Configuration.ImageResizeMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(request.FolderPath) || request.TargetSizeKb <= 0 || request.FanartTargetSizeKb is <= 0)
        {
            return BadRequest("A folder path and target sizes greater than zero are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        mapping.FolderPath = request.FolderPath.Trim();
        mapping.TargetSizeKb = request.TargetSizeKb;
        mapping.FanartTargetSizeKb = request.FanartTargetSizeKb ?? mapping.FanartTargetSizeKb;
        mapping.ArtworkFields = NormalizeArtworkFields(request.ArtworkFields);
        mapping.ScheduledRun = request.ScheduledRun ?? mapping.ScheduledRun;
        mapping.LastRunAtUtc = null;
        mapping.LastRunItemsScanned = 0;
        mapping.LastRunArtworkPulled = 0;
        mapping.LastRunImagesResized = 0;
        mapping.LastRunBytesSaved = 0;
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Trims and drops anything that isn't a real supported artwork field
    /// (and de-dupes) from a raw field list from the config page - shared
    /// by <see cref="AddImageResizeMapping"/> and <see cref="EditImageResizeMapping"/>,
    /// same pattern as <see cref="NormalizeFields"/>.
    /// </summary>
    private static List<string> NormalizeArtworkFields(IEnumerable<string>? fields)
    {
        return (fields ?? Enumerable.Empty<string>())
            .Where(f => ArtworkFetchService.SupportedFields.Contains(f))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Removes a saved image-resize mapping. Only deletes the saved rule -
    /// never touches any image file on its own, since resizing is
    /// destructive/non-reversible (unlike a tag, there's no "un-resize").
    /// </summary>
    /// <param name="id">The mapping id to delete.</param>
    /// <returns>No content on success.</returns>
    [HttpDelete("image-resize-mappings/{id}")]
    public ActionResult DeleteImageResizeMapping([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.ImageResizeMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        Plugin.Instance.Configuration.ImageResizeMappings.Remove(mapping);
        Plugin.Instance.SaveConfiguration();
        return NoContent();
    }

    /// <summary>
    /// Trims and drops anything that isn't a real supported field (and
    /// de-dupes) from a raw field list from the config page - shared by
    /// <see cref="AddEnrichmentMapping"/> and <see cref="EditEnrichmentMapping"/>.
    /// </summary>
    private static List<string> NormalizeFields(IEnumerable<string>? fields)
    {
        return (fields ?? Enumerable.Empty<string>())
            .Where(f => TmdbEnrichmentService.SupportedFields.Contains(f))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Runs one tag mapping now, with its own action, as a background task
    /// (Dashboard &gt; Scheduled Tasks shows its progress). If the task is
    /// already running, this run follows straight after.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>202 Accepted once queued.</returns>
    [HttpPost("mappings/{id}/run")]
    public ActionResult RunTagMappingNow([FromRoute] string id)
    {
        if (Plugin.Instance!.Configuration.Mappings.All(m => m.Id != id))
        {
            return NotFound();
        }

        Plugin.Instance.RunNow.Add(ApplyMappingsTask.TaskKey, id);
        _taskManager.QueueScheduledTask<ApplyMappingsTask>();
        return Accepted();
    }

    /// <summary>
    /// Runs one enrichment mapping now; see <see cref="RunTagMappingNow"/>.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>202 Accepted once queued.</returns>
    [HttpPost("enrichment-mappings/{id}/run")]
    public ActionResult RunEnrichmentMappingNow([FromRoute] string id)
    {
        if (Plugin.Instance!.Configuration.EnrichmentMappings.All(m => m.Id != id))
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(Plugin.Instance.Configuration.TmdbApiKey))
        {
            return BadRequest(NoTmdbKey);
        }

        Plugin.Instance.RunNow.Add(ApplyEnrichmentTask.TaskKey, id);
        _taskManager.QueueScheduledTask<ApplyEnrichmentTask>();
        return Accepted();
    }

    /// <summary>
    /// Runs one artwork mapping now; see <see cref="RunTagMappingNow"/>.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>202 Accepted once queued.</returns>
    [HttpPost("image-resize-mappings/{id}/run")]
    public ActionResult RunArtworkMappingNow([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.ImageResizeMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        if (mapping.ArtworkFields.Count > 0 && string.IsNullOrWhiteSpace(Plugin.Instance.Configuration.TmdbApiKey))
        {
            return BadRequest(NoTmdbKey);
        }

        Plugin.Instance.RunNow.Add(ApplyImageResizeTask.TaskKey, id);
        _taskManager.QueueScheduledTask<ApplyImageResizeTask>();
        return Accepted();
    }

    /// <summary>
    /// What one tag mapping would change if it ran now. Reads the library
    /// only; nothing is written.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>A one-line summary and up to ten examples.</returns>
    [HttpGet("mappings/{id}/preview")]
    public ActionResult<MappingPreviewResponse> PreviewTagMapping([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.Mappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        var (summary, lines) = MappingPreview.ForTags(_libraryManager, mapping);
        return new MappingPreviewResponse(summary, lines);
    }

    /// <summary>
    /// What one enrichment mapping would look at if it ran now. Reads the
    /// library and the NFO files only; TMDB is not asked.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>A one-line summary and up to ten examples.</returns>
    [HttpGet("enrichment-mappings/{id}/preview")]
    public ActionResult<MappingPreviewResponse> PreviewEnrichmentMapping([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.EnrichmentMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        var (summary, lines) = MappingPreview.ForEnrichment(_libraryManager, mapping);
        return new MappingPreviewResponse(summary, lines);
    }

    /// <summary>
    /// What one artwork mapping would shrink if it ran now. Reads file sizes
    /// and picture sizes only; nothing is written or downloaded.
    /// </summary>
    /// <param name="id">The mapping id.</param>
    /// <returns>A one-line summary and up to ten examples.</returns>
    [HttpGet("image-resize-mappings/{id}/preview")]
    public ActionResult<MappingPreviewResponse> PreviewArtworkMapping([FromRoute] string id)
    {
        var mapping = Plugin.Instance!.Configuration.ImageResizeMappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        var (summary, lines) = MappingPreview.ForArtwork(_libraryManager, _imageEncoder, mapping);
        return new MappingPreviewResponse(summary, lines);
    }

    private const string NoTmdbKey = "Set a TMDB API key in Settings first.";

    private const string NotInsideLibrary = "That path is not inside one of this server's libraries.";

    private const string NotALibraryFolder = "That folder is not inside, or above, one of this server's libraries.";

    private const string InSkippedLibrary = "That folder is in a home videos and photos library. Artwork resizing leaves those alone.";

    /// <summary>
    /// Whether a mapping's folder is inside a library or above one (a
    /// mapping on a shared parent covers every library under it).
    /// </summary>
    private bool IsLibraryFolder(string folderPath)
    {
        if (!LibraryPaths.TryGetFullPath(folderPath, out var full))
        {
            return false;
        }

        var locations = LibraryPaths.GetLocations(_libraryManager);
        return locations.Any(loc => LibraryPaths.IsUnder(full, loc)) || LibraryPaths.IsAboveLibrary(full, locations);
    }

    /// <summary>
    /// Returns the currently saved mappings.
    /// </summary>
    /// <returns>The saved mappings.</returns>
    [HttpGet("mappings")]
    public ActionResult<List<FolderTagMapping>> GetMappings()
    {
        return Plugin.Instance!.Configuration.Mappings;
    }

    /// <summary>
    /// Adds a new folder-to-tag mapping. Purely a config-save - it doesn't
    /// touch any media items until it runs: Run now, or the scheduled task
    /// when it is set to run on schedule.
    /// </summary>
    /// <param name="request">The folder path and tags to save.</param>
    /// <returns>The saved mapping, including its generated id.</returns>
    [HttpPost("mappings")]
    public ActionResult<FolderTagMapping> AddMapping([FromBody] MappingRequest request)
    {
        var tagNames = NormalizeTagNames(request.TagNames);
        if (string.IsNullOrWhiteSpace(request.FolderPath) || tagNames.Count == 0)
        {
            return BadRequest("A folder path and at least one tag are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        var mapping = new FolderTagMapping
        {
            FolderPath = request.FolderPath.Trim(),
            TagNames = tagNames,
            Action = request.Action == "Remove" ? "Remove" : "Add",
            ScheduledRun = request.ScheduledRun ?? false,
        };
        Plugin.Instance!.Configuration.Mappings.Add(mapping);
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Changes an existing mapping's folder path and/or tags. Since those
    /// describe a different rule than whatever last actually ran, this
    /// clears the mapping's "Last run" summary back to "never run" -
    /// leaves <see cref="FolderTagMapping.PendingAction"/> alone, though,
    /// since that's the admin's next-run choice, not a fact about the past.
    /// </summary>
    /// <param name="id">The mapping id to edit.</param>
    /// <param name="request">The new folder path and tags.</param>
    /// <returns>The updated mapping.</returns>
    [HttpPut("mappings/{id}")]
    public ActionResult<FolderTagMapping> EditMapping([FromRoute] string id, [FromBody] MappingRequest request)
    {
        var mapping = Plugin.Instance!.Configuration.Mappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        var tagNames = NormalizeTagNames(request.TagNames);
        if (string.IsNullOrWhiteSpace(request.FolderPath) || tagNames.Count == 0)
        {
            return BadRequest("A folder path and at least one tag are required.");
        }

        if (!IsLibraryFolder(request.FolderPath))
        {
            return BadRequest(NotALibraryFolder);
        }

        mapping.FolderPath = request.FolderPath.Trim();
        mapping.TagNames = tagNames;
        if (request.Action is "Add" or "Remove")
        {
            mapping.Action = request.Action;
        }

        mapping.ScheduledRun = request.ScheduledRun ?? mapping.ScheduledRun;
        mapping.LastRunAction = string.Empty;
        mapping.LastRunAtUtc = null;
        mapping.LastRunItemsScanned = 0;
        mapping.LastRunItemsChanged = 0;
        Plugin.Instance.SaveConfiguration();
        return mapping;
    }

    /// <summary>
    /// Removes a saved mapping. This only deletes the saved rule - it does
    /// not, by itself, strip the tags back off any items that already have
    /// them. Pass <paramref name="alsoRemoveTag"/> to strip them from
    /// everything under the folder first.
    /// </summary>
    /// <param name="id">The mapping id to delete.</param>
    /// <param name="alsoRemoveTag">Whether to strip the tags from matching items before deleting the mapping.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content on success.</returns>
    [HttpDelete("mappings/{id}")]
    public async Task<ActionResult> DeleteMapping(
        [FromRoute] string id,
        [FromQuery] bool alsoRemoveTag,
        CancellationToken cancellationToken)
    {
        var mapping = Plugin.Instance!.Configuration.Mappings.FirstOrDefault(m => m.Id == id);
        if (mapping is null)
        {
            return NotFound();
        }

        if (alsoRemoveTag)
        {
            await TagSyncEngine.RunAsync(_libraryManager, mapping.FolderPath, mapping.TagNames, remove: true, cancellationToken, _logger)
                .ConfigureAwait(false);
        }

        Plugin.Instance.Configuration.Mappings.Remove(mapping);
        Plugin.Instance.SaveConfiguration();
        return NoContent();
    }

    /// <summary>
    /// Trims, drops blanks from, and case-insensitively de-dupes a raw tag
    /// list from the config page - shared by <see cref="AddMapping"/> and
    /// <see cref="EditMapping"/> so both enforce the same rules.
    /// </summary>
    private static List<string> NormalizeTagNames(IEnumerable<string>? tagNames)
    {
        return (tagNames ?? Enumerable.Empty<string>())
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// "Danger zone" action: queues <see cref="PurgeTagTask"/> to strip
    /// <paramref name="request"/>'s tag from every item on the entire
    /// server that has it - not scoped to any mapping's folder, and
    /// independent of whatever mappings exist. Does not delete or change
    /// any saved mapping; a mapping whose tags include this one will
    /// simply recreate it the next time its "Add" action runs.
    /// Fire-and-forget, like Run now: this used to run synchronously and block the request until
    /// done, which meant a slow (unscoped, whole-server) purge could
    /// outrun the browser's own request and report a false failure even
    /// though the server finished it successfully anyway - see
    /// <see cref="PurgeTagTask"/>'s own doc comment. <see cref="GetPurgeStatus"/>
    /// is how the config page reports the result once it's actually done.
    /// </summary>
    /// <param name="request">The tag to remove everywhere.</param>
    /// <returns>202 Accepted once the task is queued.</returns>
    [HttpPost("purge-tag")]
    public ActionResult PurgeTag([FromBody] PurgeTagRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TagName))
        {
            return BadRequest("A tag name is required.");
        }

        Plugin.Instance!.PendingPurgeTagName = request.TagName.Trim();
        _taskManager.Execute<PurgeTagTask>();
        return Accepted();
    }

    /// <summary>
    /// Returns the most recent Danger zone purge's result, for the config
    /// page to show under the purge button - <see cref="PurgeTagTask"/> has
    /// no other way to report back once it's finished running in the
    /// background. <see cref="PurgeStatus.TagName"/> is empty if nothing's
    /// been purged yet.
    /// </summary>
    /// <returns>The last purge's summary.</returns>
    [HttpGet("purge-status")]
    public ActionResult<PurgeStatus> GetPurgeStatus()
    {
        var config = Plugin.Instance!.Configuration;
        return new PurgeStatus(
            config.LastPurgeTagName,
            config.LastPurgeAtUtc,
            config.LastPurgeItemsScanned,
            config.LastPurgeItemsChanged,
            config.LastPurgeNfoFilesUpdated,
            config.LastPurgeDurationSeconds,
            config.LastPurgeEnd);
    }

    /// <summary>
    /// Request body for <see cref="AddMapping"/> and <see cref="EditMapping"/>.
    /// </summary>
    /// <param name="FolderPath">The folder path to map.</param>
    /// <param name="TagNames">The tags to apply/remove for that folder, together.</param>
    /// <param name="Action">"Add" (the default) or "Remove"; left as it was on edit when not given.</param>
    /// <param name="ScheduledRun">Whether it runs on schedule; left as it was on edit when not given.</param>
    public record MappingRequest(string FolderPath, List<string> TagNames, string? Action = null, bool? ScheduledRun = null);

    /// <summary>
    /// Request body for <see cref="PurgeTag"/>.
    /// </summary>
    /// <param name="TagName">The tag to remove from every item on the server.</param>
    public record PurgeTagRequest(string TagName);

    /// <summary>
    /// Response body for <see cref="GetPurgeStatus"/>.
    /// </summary>
    /// <param name="TagName">The tag last purged, or empty if none has been.</param>
    /// <param name="AtUtc">When that purge ran, in UTC.</param>
    /// <param name="ItemsScanned">How many items existed on the server at the time.</param>
    /// <param name="ItemsChanged">How many of those actually had the tag removed.</param>
    /// <param name="NfoFilesUpdated">How many NFO files were patched to match.</param>
    /// <param name="DurationSeconds">How long the purge took, or ran before it was stopped.</param>
    /// <param name="End">How it ended: "Finished", "Stopped" or "Failed"; empty for older versions.</param>
    public record PurgeStatus(string TagName, DateTime? AtUtc, int ItemsScanned, int ItemsChanged, int NfoFilesUpdated, double DurationSeconds, string End);

    /// <summary>
    /// Response body for <see cref="GetNfoPreview"/>.
    /// </summary>
    /// <param name="ItemId">The library item the NFO belongs to: a save names it, so the text can only go back to this item's file.</param>
    /// <param name="ItemName">The library item's own display name, for the preview panel's heading.</param>
    /// <param name="NfoPath">The resolved NFO file path, shown so the admin can confirm it's the right file.</param>
    /// <param name="Raw">The NFO file's raw contents.</param>
    public record NfoPreviewResponse(Guid ItemId, string ItemName, string NfoPath, string Raw);

    /// <summary>
    /// Request body for <see cref="SaveNfo"/>.
    /// </summary>
    /// <param name="ItemId">The item <see cref="GetNfoPreview"/> returned.</param>
    /// <param name="NfoPath">The NFO file <see cref="GetNfoPreview"/> returned; the save is refused if the item's NFO is now a different file.</param>
    /// <param name="Raw">The new NFO file contents, written exactly as given once validated.</param>
    public record NfoSaveRequest(Guid ItemId, string NfoPath, string Raw);

    /// <summary>
    /// Response body for <see cref="SaveNfo"/> - see its own doc comment
    /// for why this is a real JSON body rather than a 204.
    /// </summary>
    /// <param name="NfoPath">The NFO file that was written.</param>
    public record NfoSaveResponse(string NfoPath);

    /// <summary>
    /// Response body for <see cref="GetSettings"/>/<see cref="SaveSettings"/>.
    /// </summary>
    /// <param name="TmdbApiKeySet">Whether a TMDB key is saved; the key itself is never sent back.</param>
    public record PluginSettingsResponse(bool TmdbApiKeySet);

    /// <summary>
    /// Request body for <see cref="SaveSettings"/>.
    /// </summary>
    /// <param name="TmdbApiKey">A new key, or blank to keep the saved one.</param>
    /// <param name="ClearTmdbApiKey">Remove the saved key.</param>
    public record PluginSettingsRequest(string? TmdbApiKey, bool ClearTmdbApiKey = false);

    /// <summary>
    /// Request body for <see cref="TestTmdbKey"/>.
    /// </summary>
    /// <param name="TmdbApiKey">The key to test, or blank to test the saved one.</param>
    public record KeyTestRequest(string? TmdbApiKey);

    /// <summary>
    /// Response body for <see cref="TestTmdbKey"/>.
    /// </summary>
    /// <param name="Ok">Whether TMDB accepted the key.</param>
    /// <param name="Message">A plain answer to show beside the button.</param>
    public record KeyTestResponse(bool Ok, string Message);

    /// <summary>
    /// Response body for the mapping previews.
    /// </summary>
    /// <param name="Summary">One line: how many titles or pictures a run would change.</param>
    /// <param name="Lines">Up to ten examples, plus anything that would be skipped.</param>
    public record MappingPreviewResponse(string Summary, List<string> Lines);

    /// <summary>
    /// Request/response body for <see cref="GetItemAddedSettings"/>/<see cref="SaveItemAddedSettings"/>.
    /// </summary>
    /// <param name="Enabled">Whether a newly-added item is automatically checked against scheduled mappings.</param>
    /// <param name="DelaySeconds">How long to wait after detection before processing.</param>
    public record ItemAddedSettingsResponse(bool Enabled, int DelaySeconds);

    /// <summary>
    /// Request body for <see cref="EnrichOne"/>.
    /// </summary>
    /// <param name="Path">Same folder-or-file path <see cref="GetNfoPreview"/> accepts.</param>
    /// <param name="Fields">Which fields to consider - a subset of <see cref="TmdbEnrichmentService.SupportedFields"/>.</param>
    public record EnrichOneRequest(string Path, List<string> Fields, bool Overwrite);

    /// <summary>
    /// Response body for <see cref="EnrichOne"/>.
    /// </summary>
    /// <param name="Enriched">Whether the NFO was actually changed.</param>
    /// <param name="Reason">
    /// A human-readable reason, always populated (even on success) - see
    /// <see cref="TmdbEnrichmentService.TryEnrichAsync"/>'s own doc comment
    /// for why this exists instead of needing Dashboard &gt; Logs.
    /// </param>
    public record EnrichOneResponse(bool Enriched, string Reason);

    /// <summary>
    /// Request body for <see cref="AddEnrichmentMapping"/> and <see cref="EditEnrichmentMapping"/>.
    /// </summary>
    /// <param name="FolderPath">The folder path to map.</param>
    /// <param name="Fields">Which fields to fill in when missing, for every eligible item under the folder.</param>
    /// <param name="Overwrite">Replace fields that already have a value (only where TMDB's differs).</param>
    /// <param name="ScheduledRun">Whether it runs on schedule; left as it was on edit when not given.</param>
    public record EnrichmentMappingRequest(string FolderPath, List<string> Fields, bool Overwrite, bool? ScheduledRun = null);

    /// <summary>
    /// Request body for <see cref="ResizeOne"/>.
    /// </summary>
    /// <param name="Path">Same folder-or-file path <see cref="GetNfoPreview"/> accepts.</param>
    /// <param name="ArtworkFields">Which artwork kinds to pull fresh from TMDB first - a subset of <see cref="ArtworkFetchService.SupportedFields"/>, or empty to skip pulling and just resize what's already there.</param>
    /// <param name="TargetSizeKb">The target file size, in kilobytes, for posters and other tall pictures.</param>
    /// <param name="FanartTargetSizeKb">The target file size, in kilobytes, for fanart and other wide pictures (300 when not given).</param>
    public record ResizeOneRequest(string Path, List<string>? ArtworkFields, int TargetSizeKb, int? FanartTargetSizeKb = null);

    /// <summary>
    /// Response body for <see cref="ResizeOne"/>.
    /// </summary>
    /// <param name="ArtworkPulled">How many artwork files were pulled fresh from TMDB.</param>
    /// <param name="ImagesResized">How many image files were actually re-encoded.</param>
    /// <param name="BytesSaved">Total bytes saved across every image resized.</param>
    /// <param name="Reason">A human-readable, per-file breakdown - every file considered, not just the ones changed.</param>
    /// <param name="Lines">The same breakdown, one line per file (and one for the TMDB fetch, when asked for), for the page to list.</param>
    public record ResizeOneResponse(int ArtworkPulled, int ImagesResized, long BytesSaved, string Reason, IReadOnlyList<string> Lines);

    /// <summary>
    /// Request body for <see cref="AddImageResizeMapping"/> and <see cref="EditImageResizeMapping"/>.
    /// </summary>
    /// <param name="FolderPath">The folder path to map.</param>
    /// <param name="ArtworkFields">Which artwork kinds to pull fresh from TMDB before resizing - a subset of <see cref="ArtworkFetchService.SupportedFields"/>, or empty to resize only.</param>
    /// <param name="TargetSizeKb">The target file size, in kilobytes, for posters and other tall pictures.</param>
    /// <param name="FanartTargetSizeKb">The target file size, in kilobytes, for fanart and other wide pictures; 300 when adding, unchanged on edit, when not given.</param>
    /// <param name="ScheduledRun">Whether it runs on schedule; left as it was on edit when not given.</param>
    public record ImageResizeMappingRequest(string FolderPath, List<string>? ArtworkFields, int TargetSizeKb, int? FanartTargetSizeKb = null, bool? ScheduledRun = null);

    /// <summary>
    /// Response body for <see cref="Browse"/>.
    /// </summary>
    /// <param name="Root">
    /// The folder whose children are being returned - either the path the
    /// caller asked for, or (on the initial, path-less call) the computed
    /// <see cref="LibraryPaths.FindCommonRoot"/>. <see langword="null"/> only in the
    /// raw-locations fallback, where <paramref name="Children"/> are
    /// unrelated library locations rather than true siblings.
    /// </param>
    /// <param name="Children">The child folder paths, sorted.</param>
    /// <param name="Files">
    /// Files directly inside <paramref name="Root"/>, sorted - only
    /// populated when the caller passed <c>includeFiles=true</c> (the NFO
    /// inspector's picker); always empty otherwise.
    /// </param>
    /// <param name="Libraries">
    /// The libraries a mapping on <paramref name="Root"/> would reach (see
    /// <see cref="LibraryPaths.LibrariesCovering"/>), so the picker can warn
    /// when an artwork mapping spans more than one. Empty in the
    /// raw-locations fallback.
    /// </param>
    public record BrowseResult(string? Root, List<string> Children, List<string> Files, List<BrowseLibrary> Libraries);

    /// <summary>
    /// One library in <see cref="BrowseResult.Libraries"/>.
    /// </summary>
    /// <param name="Name">The library's name.</param>
    /// <param name="ArtworkSkipped">Whether artwork runs leave it alone (a home videos and photos library).</param>
    public record BrowseLibrary(string Name, bool ArtworkSkipped);
}
