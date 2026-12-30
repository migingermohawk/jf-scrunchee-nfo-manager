using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Pulls fresh poster/fanart/season-poster artwork from TMDB and writes it
/// straight over whatever's already on disk. Unlike
/// <see cref="TmdbEnrichmentService"/>, this is always-overwrite by
/// design - there's no
/// gap-fill mode, since the whole point is replacing existing artwork with
/// TMDB's current pick, not just filling in what's missing.
///
/// Writes the same filenames Kodi/Jellyfin already expect
/// (poster.jpg/fanart.jpg, or &lt;video-filename&gt;-poster.jpg for a movie
/// in a mixed folder - same split <see cref="NfoService.ResolveNfoPath"/>
/// uses) so a later Jellyfin refresh picks the new file up as the item's
/// own artwork, not an orphaned extra image. Once the new file is safely in
/// place, deletes any existing file with the same base name but a different
/// image extension (e.g. a stale poster.png) so an overwrite never leaves
/// two competing artwork files for the same slot. Only .jpg/.jpeg/.png/.webp
/// images up to <see cref="MaxDownloadBytes"/> are downloaded.
/// </summary>
public static class ArtworkFetchService
{
    /// <summary>
    /// Every artwork kind this service knows how to pull - the valid values
    /// for a saved image-resize mapping's artwork-pull fields and the
    /// one-off action's own field selection. "fanart" covers what TMDB
    /// calls a backdrop (Kodi/Jellyfin's "fanart" and TMDB's "backdrop" are
    /// the same thing; there is no separate "background art").
    /// </summary>
    public static readonly string[] SupportedFields = ["poster", "fanart", "seasonposter"];

    private const string TmdbApiBase = "https://api.themoviedb.org/3";
    private const string TmdbImageBase = "https://image.tmdb.org/t/p/original";

    /// <summary>
    /// The largest picture downloaded from TMDB, in bytes (30 MB): far above
    /// any real poster or fanart, low enough that a bad answer can't fill
    /// the server's memory or disk.
    /// </summary>
    internal const long MaxDownloadBytes = 30L * 1024 * 1024;

    /// <summary>
    /// Pulls and writes whichever of <paramref name="fields"/> apply to
    /// <paramref name="item"/>'s kind - Movie/Series support "poster" and
    /// "fanart"; Season supports "seasonposter" only (TMDB has no
    /// per-season backdrop). Every matched field is always overwritten when
    /// TMDB has an image for it, regardless of what's already on disk.
    /// </summary>
    /// <param name="item">The item to pull artwork for - Movie, Series, or Season.</param>
    /// <param name="httpClient">An <see cref="HttpClient"/> the caller owns (this never disposes it).</param>
    /// <param name="apiKey">The admin's own TMDB v3 API key.</param>
    /// <param name="fields">Which artwork kinds to pull - a subset of <see cref="SupportedFields"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - logs the resolved path and outcome, same pattern as <see cref="TmdbEnrichmentService"/>.</param>
    /// <returns>
    /// Whether anything was actually written, a human-readable reason
    /// (always populated, even on success), and the full paths of every
    /// file written - a caller that also wants to shrink the result toward
    /// a target size feeds these straight into <see cref="ImageResizeService.TryResizeToTarget"/>
    /// without needing to re-scan the folder.
    /// </returns>
    public static async Task<(bool Changed, string Reason, List<string> WrittenFiles)> TryFetchAsync(
        BaseItem item,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        var (changed, reason, written, _) = await TryFetchForRunAsync(item, httpClient, apiKey, fields, cancellationToken, logger).ConfigureAwait(false);
        return (changed, reason, written);
    }

    /// <summary>
    /// <see cref="TryFetchAsync"/>, also saying whether a run should try the
    /// title again next time: the TMDB lookup or a download failed. Folder
    /// runs use it to remember finished titles (<see cref="RunMemory"/>).
    /// </summary>
    internal static async Task<(bool Changed, string Reason, List<string> WrittenFiles, bool Retry)> TryFetchForRunAsync(
        BaseItem item,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return (false, "No TMDB API key is set.", [], false);
        }

        if (fields.Count == 0)
        {
            return (false, "No artwork types selected.", [], false);
        }

        return item switch
        {
            Movie movie => await FetchForMovieOrSeriesAsync(movie, isMovie: true, httpClient, apiKey, fields, cancellationToken, logger)
                .ConfigureAwait(false),
            Series series => await FetchForMovieOrSeriesAsync(series, isMovie: false, httpClient, apiKey, fields, cancellationToken, logger)
                .ConfigureAwait(false),
            Season season => await FetchForSeasonAsync(season, httpClient, apiKey, fields, cancellationToken, logger).ConfigureAwait(false),
            _ => (false, $"\"{item.Name}\" is a {item.GetType().Name}, not a Movie, Series, or Season - not supported.", [], false),
        };
    }

    private static async Task<(bool, string, List<string>, bool)> FetchForMovieOrSeriesAsync(
        BaseItem item,
        bool isMovie,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        var wantsPoster = fields.Contains("poster");
        var wantsFanart = fields.Contains("fanart");
        if (!wantsPoster && !wantsFanart)
        {
            return (false, $"Neither Poster nor Fanart selected for \"{item.Name}\".", [], false);
        }

        if (string.IsNullOrEmpty(item.Path))
        {
            return (false, $"\"{item.Name}\" has no path on disk.", [], false);
        }

        // A Movie's own Path is always its video FILE, mixed-folder or not
        // (same as NfoService.ResolveNfoPath's own handling), so treating it
        // as the folder would try to create a directory named after the
        // video file. A Series'
        // own Path, by contrast, genuinely IS its folder (tvshow.nfo always
        // lives directly inside it).
        var isMixedMovie = isMovie && item is Movie { IsInMixedFolder: true };
        var folder = isMovie ? item.ContainingFolderPath ?? string.Empty : item.Path;
        var baseName = isMixedMovie ? Path.GetFileNameWithoutExtension(item.Path) : null;
        string PosterBaseName() => baseName is null ? "poster" : $"{baseName}-poster";
        string FanartBaseName() => baseName is null ? "fanart" : $"{baseName}-fanart";

        var tmdbId = NfoService.ResolveTmdbId(item);
        if (tmdbId is null)
        {
            var reason = $"\"{item.Name}\" has no TMDB id - checked both Jellyfin's own cached provider id and the "
                + "NFO's own <uniqueid type=\"tmdb\">/<tmdbid> elements.";
            logger?.LogInformation("ArtworkFetchService: {Reason}", reason);
            return (false, reason, [], false);
        }

        var pathSegment = $"{(isMovie ? "movie" : "tv")}/{Uri.EscapeDataString(tmdbId)}";
        var images = await FetchImagesAsync(httpClient, pathSegment, apiKey, cancellationToken, logger)
            .ConfigureAwait(false);
        if (images is null)
        {
            var reason = $"TMDB images lookup failed for \"{item.Name}\" (id {tmdbId}).";
            logger?.LogWarning("ArtworkFetchService: {Reason}", reason);
            return (false, reason, [], true);
        }

        var written = new List<string>();
        var messages = new List<string>();
        var downloadFailed = false;
        var language = ItemLanguage.TwoLetter(ItemLanguage.Language(item));
        var original = await FetchOriginalLanguageAsync(httpClient, pathSegment, apiKey, cancellationToken, logger).ConfigureAwait(false);

        if (wantsPoster)
        {
            var posterPath = PickBestImage(images.Value, "posters", preferTitled: true, language, original);
            if (posterPath is null)
            {
                messages.Add("No poster found on TMDB.");
            }
            else
            {
                var saved = await DownloadAndReplaceAsync(httpClient, posterPath, folder, PosterBaseName(), cancellationToken, logger)
                    .ConfigureAwait(false);
                if (saved is not null)
                {
                    written.Add(saved);
                    messages.Add($"Poster saved to {Path.GetFileName(saved)}.");
                }
                else
                {
                    messages.Add("Failed to download/save the poster.");
                    downloadFailed = true;
                }
            }
        }

        if (wantsFanart)
        {
            var backdropPath = PickBestImage(images.Value, "backdrops", preferTitled: false, language, original);
            if (backdropPath is null)
            {
                messages.Add("No fanart/backdrop found on TMDB.");
            }
            else
            {
                var saved = await DownloadAndReplaceAsync(httpClient, backdropPath, folder, FanartBaseName(), cancellationToken, logger)
                    .ConfigureAwait(false);
                if (saved is not null)
                {
                    written.Add(saved);
                    messages.Add($"Fanart saved to {Path.GetFileName(saved)}.");
                }
                else
                {
                    messages.Add("Failed to download/save the fanart.");
                    downloadFailed = true;
                }
            }
        }

        return (written.Count > 0, string.Join(" ", messages), written, downloadFailed);
    }

    private static async Task<(bool, string, List<string>, bool)> FetchForSeasonAsync(
        Season season,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        if (!fields.Contains("seasonposter"))
        {
            return (false, $"Season poster not selected for \"{season.Name}\".", [], false);
        }

        var seasonNumber = season.IndexNumber;
        if (seasonNumber is null)
        {
            return (false, $"\"{season.Name}\" has no season number.", [], false);
        }

        var series = season.Series;
        var tmdbId = series is not null ? NfoService.ResolveTmdbId(series) : null;
        if (tmdbId is null)
        {
            var reason = $"The series for \"{season.Name}\" has no TMDB id - checked both Jellyfin's own cached "
                + "provider id and the series NFO's own <uniqueid type=\"tmdb\">/<tmdbid> elements.";
            logger?.LogInformation("ArtworkFetchService: {Reason}", reason);
            return (false, reason, [], false);
        }

        var images = await FetchImagesAsync(
                httpClient, $"tv/{Uri.EscapeDataString(tmdbId)}/season/{seasonNumber.Value}", apiKey, cancellationToken, logger)
            .ConfigureAwait(false);
        if (images is null)
        {
            var reason = $"TMDB season-images lookup failed for \"{season.Name}\" (series id {tmdbId}, season {seasonNumber}).";
            logger?.LogWarning("ArtworkFetchService: {Reason}", reason);
            return (false, reason, [], true);
        }

        var original = await FetchOriginalLanguageAsync(httpClient, $"tv/{Uri.EscapeDataString(tmdbId)}", apiKey, cancellationToken, logger)
            .ConfigureAwait(false);
        var posterPath = PickBestImage(images.Value, "posters", preferTitled: true, ItemLanguage.TwoLetter(ItemLanguage.Language(season)), original);
        if (posterPath is null)
        {
            return (false, $"No season poster found on TMDB for \"{season.Name}\".", [], false);
        }

        // A season with its own real subfolder (library organized with one
        // folder per season) gets a plain poster.jpg inside that folder,
        // matching how Jellyfin reads a Movie's/Series' own poster. A
        // season with no subfolder of its own (the common "flat" layout -
        // Season.Path falls back to the series' own folder in that case)
        // instead gets the Kodi convention for that: a season-number-
        // prefixed file sitting in the series' own root folder, so it
        // doesn't collide with the series' own poster.jpg there.
        var seriesPath = season.SeriesPath;
        var hasOwnFolder = !string.IsNullOrEmpty(season.Path)
            && !string.Equals(season.Path, seriesPath, StringComparison.OrdinalIgnoreCase);
        var folder = hasOwnFolder ? season.Path! : seriesPath;
        if (string.IsNullOrEmpty(folder))
        {
            return (false, $"Could not resolve a folder to write the season poster for \"{season.Name}\".", [], false);
        }

        var baseName = hasOwnFolder ? "poster" : $"season{seasonNumber.Value:D2}-poster";
        var saved = await DownloadAndReplaceAsync(httpClient, posterPath, folder, baseName, cancellationToken, logger).ConfigureAwait(false);
        return saved is not null
            ? (true, $"Season poster saved to {Path.GetFileName(saved)}.", [saved], false)
            : (false, "Failed to download/save the season poster.", [], true);
    }

    private static Task<JsonElement?> FetchImagesAsync(HttpClient httpClient, string pathSegment, string apiKey, CancellationToken cancellationToken, ILogger? logger)
    {
        // No language filter: every language comes back, and PickBestImage chooses.
        var url = $"{TmdbApiBase}/{pathSegment}/images?api_key={Uri.EscapeDataString(apiKey)}";
        return TmdbHttp.GetJsonObjectAsync(httpClient, url, cancellationToken, logger);
    }

    /// <summary>
    /// The title's original language on TMDB ("ja" for a Japanese film),
    /// for the poster ranking. A failed lookup only loses that tier.
    /// </summary>
    private static async Task<string?> FetchOriginalLanguageAsync(HttpClient httpClient, string pathSegment, string apiKey, CancellationToken cancellationToken, ILogger? logger)
    {
        var url = $"{TmdbApiBase}/{pathSegment}?api_key={Uri.EscapeDataString(apiKey)}";
        var details = await TmdbHttp.GetJsonObjectAsync(httpClient, url, cancellationToken, logger).ConfigureAwait(false);
        return details is { } root ? ItemLanguage.TwoLetter(StringOrNull(root, "original_language")) : null;
    }

    /// <summary>
    /// How many votes of <see cref="PriorVote"/> every picture is counted
    /// as having on top of its own, so an average from a handful of votes
    /// counts for less than one from many: a single 10.0 vote no longer
    /// beats fifty votes averaging 6.0.
    /// </summary>
    internal const double PriorVotes = 10;

    /// <summary>The middle of TMDB's 0-10 vote scale.</summary>
    internal const double PriorVote = 5;

    /// <summary>
    /// Picks the single best image from a TMDB images response array: the
    /// preferred language first, then the highest vote, weighted by how
    /// many votes there are (NFO-13). On TMDB an image with no language is
    /// textless (no title on it).
    /// A poster should carry the title: the title's metadata language
    /// first, then English, then the title's original language, then
    /// textless, then anything else. Fanart is background art: textless
    /// first, then the metadata language, English and the original
    /// language.
    /// </summary>
    /// <param name="imagesRoot">TMDB's <c>/images</c> response.</param>
    /// <param name="arrayName"><c>posters</c> or <c>backdrops</c>.</param>
    /// <param name="preferTitled">True for posters (a language before textless), false for fanart (textless first).</param>
    /// <param name="language">The title's metadata language, two letters ("de"), or <see langword="null"/>.</param>
    /// <param name="originalLanguage">The title's original language on TMDB, two letters, or <see langword="null"/>.</param>
    internal static string? PickBestImage(JsonElement imagesRoot, string arrayName, bool preferTitled, string? language = null, string? originalLanguage = null)
    {
        if (!imagesRoot.TryGetProperty(arrayName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestPath = null;
        var bestScore = double.MinValue;
        foreach (var image in array.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var filePath = StringOrNull(image, "file_path");
            if (string.IsNullOrEmpty(filePath))
            {
                continue;
            }

            var score = (LanguageTier(ItemLanguage.TwoLetter(StringOrNull(image, "iso_639_1")), preferTitled, language, originalLanguage) * 100)
                + WeightedVote(image);
            if (score > bestScore)
            {
                bestScore = score;
                bestPath = filePath;
            }
        }

        return bestPath;
    }

    private static int LanguageTier(string? imageLanguage, bool preferTitled, string? language, string? originalLanguage)
    {
        if (imageLanguage is null)
        {
            return preferTitled ? 1 : 4;
        }

        if (imageLanguage == language)
        {
            return preferTitled ? 4 : 3;
        }

        if (imageLanguage == "en")
        {
            return preferTitled ? 3 : 2;
        }

        if (imageLanguage == originalLanguage)
        {
            return preferTitled ? 2 : 1;
        }

        return 0;
    }

    /// <summary>
    /// The image's average vote, pulled towards <see cref="PriorVote"/> by
    /// <see cref="PriorVotes"/>. An average with no count counts as one vote.
    /// </summary>
    private static double WeightedVote(JsonElement image)
    {
        var average = image.TryGetProperty("vote_average", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0.0;
        var count = image.TryGetProperty("vote_count", out var c) && c.ValueKind == JsonValueKind.Number ? Math.Max(0, c.GetDouble()) : 1.0;
        return ((average * count) + (PriorVote * PriorVotes)) / (count + PriorVotes);
    }

    private static string? StringOrNull(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// Downloads <paramref name="tmdbFilePath"/> and writes it as
    /// <paramref name="baseName"/> inside <paramref name="folder"/>, through
    /// a temporary file so a failed download or write never leaves a broken
    /// or missing picture. Only after that, removes any file with the same
    /// base name but a different image extension (e.g. a stale poster.png
    /// when TMDB's image is a .jpg), so there are never two files for the
    /// same artwork slot.
    /// </summary>
    private static async Task<string?> DownloadAndReplaceAsync(
        HttpClient httpClient,
        string tmdbFilePath,
        string folder,
        string baseName,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        var extension = Path.GetExtension(tmdbFilePath).ToLowerInvariant();
        if (!ImageResizeService.SupportedExtensions.Contains(extension))
        {
            logger?.LogWarning("ArtworkFetchService: skipped {TmdbFilePath} - only .jpg, .jpeg, .png and .webp pictures are downloaded.", tmdbFilePath);
            return null;
        }

        byte[]? bytes;
        try
        {
            bytes = await DownloadCappedAsync(httpClient, $"{TmdbImageBase}{tmdbFilePath}", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TmdbHttp.IsLookupFailure(ex, cancellationToken))
        {
            logger?.LogWarning(ex, "ArtworkFetchService: failed to download {TmdbFilePath}", tmdbFilePath);
            return null;
        }

        if (bytes is null)
        {
            logger?.LogWarning("ArtworkFetchService: skipped {TmdbFilePath} - larger than {Max} MB.", tmdbFilePath, MaxDownloadBytes / (1024 * 1024));
            return null;
        }

        var destination = Path.Combine(folder, baseName + extension);
        try
        {
            Directory.CreateDirectory(folder);
            SafeFileWriter.Replace(destination, temp => File.WriteAllBytes(temp, bytes));
            logger?.LogInformation("ArtworkFetchService: wrote {Destination} ({Bytes} bytes)", destination, bytes.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "ArtworkFetchService: failed to write artwork to {Folder}/{BaseName}", folder, baseName);
            return null;
        }

        foreach (var otherExtension in ImageResizeService.SupportedExtensions)
        {
            var otherPath = Path.Combine(folder, baseName + otherExtension);
            if (string.Equals(otherExtension, extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(otherPath))
            {
                continue;
            }

            try
            {
                File.Delete(otherPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "ArtworkFetchService: wrote {Destination} but could not remove the old {OtherPath}", destination, otherPath);
            }
        }

        return destination;
    }

    /// <summary>
    /// Downloads <paramref name="url"/>, refusing anything larger than
    /// <see cref="MaxDownloadBytes"/>.
    /// </summary>
    /// <returns>The bytes, or <see langword="null"/> when it is too large.</returns>
    private static async Task<byte[]?> DownloadCappedAsync(HttpClient httpClient, string url, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxDownloadBytes)
        {
            return null;
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxDownloadBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
