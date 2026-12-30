using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Fills in selected fields in a Movie's or Series' NFO from TMDB.
/// Gap-fill by default (only touches a field that's currently empty/
/// missing), so the NFO file - not only Jellyfin's database - holds the
/// complete metadata. <paramref name="overwrite"/>
/// on <see cref="TryEnrichAsync"/> switches every requested field to always
/// replace with TMDB's value regardless of what's currently there, since
/// gap-fill alone can never correct a field that holds a stale or wrong
/// value.
///
/// This is NFO-only (it never touches Jellyfin's DB directly); the point is
/// that the NFO becomes the durable, correct source, and a later refresh
/// (this server's own metadata source is NFO-only - see
/// <see cref="NfoService"/>'s own doc comment for why that matters) picks
/// the enriched values up into the DB on its own. The one exception is
/// "tag" (TMDB keywords), which also updates the DB's tags straight away,
/// the same way the tag mappings do.
///
/// Episode is deliberately unsupported (unlike <see cref="NfoService"/>,
/// which handles it fine for tags) - the fields here are overwhelmingly
/// show/movie-level data in TMDB's API, not meaningfully different per-
/// episode, and a real episode NFO already shows this (its own
/// &lt;studio /&gt; empty, inherited from the show) - scope decision, not
/// an oversight.
/// </summary>
public static class TmdbEnrichmentService
{
    /// <summary>
    /// Every field this service knows how to enrich - the valid values for
    /// <see cref="Configuration.FolderEnrichmentMapping.Fields"/> and the
    /// one-off "Enrich this NFO" action's own field selection.
    /// </summary>
    public static readonly string[] SupportedFields =
        ["studio", "genre", "plot", "rating", "premiered", "actor", "originaltitle", "tagline", "outline", "mpaa", "status", "set", "country", "tag"];

    /// <summary>
    /// How many TMDB cast members to write when enriching &lt;actor&gt; -
    /// TMDB credits lists can run to 50+ names including bit parts; capped
    /// to the top-billed, same spirit as a typical Kodi scraper's own
    /// cast-list length rather than dumping everything.
    /// </summary>
    private const int MaxActors = 20;

    private const string TmdbApiBase = "https://api.themoviedb.org/3";

    /// <summary>
    /// Enriches <paramref name="item"/>'s existing NFO with whichever of
    /// <paramref name="fields"/> are both requested and currently empty.
    /// Fetches TMDB details at most once per call, only if at least one
    /// requested field actually needs filling (an item whose NFO already
    /// has every requested field populated never hits the network).
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface - persists "tag" to the DB.</param>
    /// <param name="item">The item to enrich - only Movie and Series are supported.</param>
    /// <param name="httpClient">An <see cref="HttpClient"/> the caller owns (this never disposes it).</param>
    /// <param name="apiKey">The admin's own TMDB v3 API key.</param>
    /// <param name="fields">Which fields to consider - a subset of <see cref="SupportedFields"/>.</param>
    /// <param name="overwrite">
    /// <c>false</c> (default): only touches a field that's currently empty.
    /// <c>true</c>: replaces every requested field with TMDB's value
    /// regardless of what's already there - for correcting stale/wrong
    /// data, not just filling gaps. Ignored for "tag", which only ever adds.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logger">Optional - logs the resolved path and outcome, same pattern as <see cref="NfoService"/>.</param>
    /// <returns>
    /// Whether the NFO was actually changed, and a human-readable reason -
    /// always populated, even on success, so a caller (the one-off "Enrich
    /// this NFO" UI action in particular) can show the admin exactly what
    /// happened without needing to go dig through Dashboard &gt; Logs.
    /// </returns>
    public static async Task<(bool Enriched, string Reason)> TryEnrichAsync(
        ILibraryManager libraryManager,
        BaseItem item,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        bool overwrite,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        var (enriched, reason, _) = await TryEnrichForRunAsync(libraryManager, item, httpClient, apiKey, fields, overwrite, cancellationToken, logger).ConfigureAwait(false);
        return (enriched, reason);
    }

    /// <summary>
    /// <see cref="TryEnrichAsync"/>, also saying whether a run should try
    /// the title again next time: the TMDB lookup failed, or the NFO could
    /// not be read or written. Folder runs use it to remember finished
    /// titles (<see cref="RunMemory"/>).
    /// </summary>
    internal static async Task<(bool Enriched, string Reason, bool Retry)> TryEnrichForRunAsync(
        ILibraryManager libraryManager,
        BaseItem item,
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string> fields,
        bool overwrite,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return (false, "No TMDB API key is set.", false);
        }

        if (fields.Count == 0)
        {
            return (false, "No fields selected.", false);
        }

        bool isMovie;
        switch (item)
        {
            case Movie:
                isMovie = true;
                break;
            case Series:
                isMovie = false;
                break;
            default:
                var reason = $"\"{item.Name}\" is a {item.GetType().Name}, not a Movie or Series - not supported.";
                logger?.LogInformation("TmdbEnrichmentService: {Reason}", reason);
                return (false, reason, false);
        }

        var path = NfoService.ResolveExistingNfoPath(item);
        if (path is null)
        {
            var reason = $"No existing NFO file found for \"{item.Name}\".";
            logger?.LogInformation("TmdbEnrichmentService: {Reason}", reason);
            return (false, reason, false);
        }

        XDocument doc;
        try
        {
            // Deliberately NOT LoadOptions.PreserveWhitespace - see
            // NfoService.TrySyncTags' own doc comment on the identical
            // line for why (removing old <genre>/<studio>/<actor> elements
            // would leave orphaned blank lines behind, and new elements would
            // land on one unindented line at the end). Save()'s default formatting re-indents the
            // whole file consistently instead.
            doc = XDocument.Load(path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            var reason = $"Failed to read {path}: {ex.Message}";
            logger?.LogWarning(ex, "TmdbEnrichmentService: failed to read {Path}", path);
            return (false, reason, true);
        }

        var root = doc.Root;
        if (root is null)
        {
            return (false, $"{path} has no root element.", false);
        }

        var tmdbId = NfoService.ResolveTmdbId(item, root);
        if (string.IsNullOrEmpty(tmdbId))
        {
            var reason = $"\"{item.Name}\" has no TMDB id - checked both Jellyfin's own cached provider id and the "
                + $"NFO's own <uniqueid type=\"tmdb\">/<tmdbid> elements.";
            logger?.LogInformation("TmdbEnrichmentService: {Reason}", reason);
            return (false, reason, false);
        }

        // NFO-13: text in the title's metadata language, the age rating for
        // its country; English fills text TMDB has no translation for.
        var language = ItemLanguage.Language(item);
        var country = ItemLanguage.Country(item);
        TmdbDetails? details = null;
        TmdbDetails? english = null;
        var changed = false;
        var fetchAttempted = false;
        var englishAttempted = false;

        async Task<TmdbDetails?> EnsureDetailsAsync()
        {
            if (!fetchAttempted)
            {
                fetchAttempted = true;
                details = await FetchDetailsAsync(httpClient, tmdbId, isMovie, apiKey, language, country, cancellationToken, logger).ConfigureAwait(false);
            }

            return details;
        }

        // TMDB leaves a text empty when it has no translation for the
        // language asked for; the English text then fills the gap.
        async Task<string?> TextAsync(Func<TmdbDetails, string?> pick)
        {
            var d = await EnsureDetailsAsync().ConfigureAwait(false);
            var value = d is null ? null : pick(d);
            if (d is not null && string.IsNullOrWhiteSpace(value) && !ItemLanguage.IsEnglish(language))
            {
                if (!englishAttempted)
                {
                    englishAttempted = true;
                    english = await FetchDetailsAsync(httpClient, tmdbId, isMovie, apiKey, "en-US", country, cancellationToken, logger).ConfigureAwait(false);
                }

                value = english is null ? null : pick(english);
            }

            return value;
        }

        // Each field is fetched only when it needs filling (gap-fill: empty;
        // Overwrite: always), and only counts as changed when the NFO really
        // ends up different - so a scheduled Overwrite run over a library
        // that already matches TMDB writes nothing and enriches nothing.
        if (fields.Contains("studio") && (overwrite || !HasValue(root, "studio")))
        {
            changed |= SetMany(root, "studio", (await EnsureDetailsAsync().ConfigureAwait(false))?.Studios);
        }

        if (fields.Contains("genre") && (overwrite || !HasValue(root, "genre")))
        {
            changed |= SetMany(root, "genre", (await EnsureDetailsAsync().ConfigureAwait(false))?.Genres);
        }

        if (fields.Contains("actor") && (overwrite || !root.Elements("actor").Any()))
        {
            changed |= SetActors(root, (await EnsureDetailsAsync().ConfigureAwait(false))?.Cast);
        }

        if (fields.Contains("plot") && (overwrite || !HasValue(root, "plot")))
        {
            changed |= SetSingle(root, "plot", await TextAsync(d => d.Overview).ConfigureAwait(false));
        }

        if (fields.Contains("rating") && (overwrite || !HasRating(root)))
        {
            changed |= SetRating(root, (await EnsureDetailsAsync().ConfigureAwait(false))?.Rating);
        }

        if (fields.Contains("premiered") && (overwrite || !HasValue(root, "premiered")))
        {
            changed |= SetSingle(root, "premiered", (await EnsureDetailsAsync().ConfigureAwait(false))?.ReleaseDate);
        }

        if (fields.Contains("originaltitle") && (overwrite || !HasValue(root, "originaltitle")))
        {
            changed |= SetSingle(root, "originaltitle", (await EnsureDetailsAsync().ConfigureAwait(false))?.OriginalTitle);
        }

        if (fields.Contains("tagline") && (overwrite || !HasValue(root, "tagline")))
        {
            changed |= SetSingle(root, "tagline", await TextAsync(d => d.Tagline).ConfigureAwait(false));
        }

        // TMDB has no field distinct from its plot/overview text - matches
        // how these NFOs already round-trip: Sonarr/Radarr's own writer
        // duplicates the same text into both <plot> and <outline>
        // (confirmed against a real tvshow.nfo), so this does the same
        // rather than leaving outline empty or inventing a shortened version.
        if (fields.Contains("outline") && (overwrite || !HasValue(root, "outline")))
        {
            changed |= SetSingle(root, "outline", await TextAsync(d => d.Overview).ConfigureAwait(false));
        }

        if (fields.Contains("mpaa") && (overwrite || !HasValue(root, "mpaa")))
        {
            changed |= SetSingle(root, "mpaa", (await EnsureDetailsAsync().ConfigureAwait(false))?.Certification);
        }

        if (fields.Contains("status") && (overwrite || !HasValue(root, "status")))
        {
            changed |= SetSingle(root, "status", (await EnsureDetailsAsync().ConfigureAwait(false))?.Status);
        }

        // Movie-only - TMDB's belongs_to_collection has no TV equivalent (a
        // Series simply never has one), so this is a silent no-op for
        // Series, same as any other field TMDB has nothing for on this
        // particular item. XElement.Value flattens all descendant text, so
        // this covers both the modern <set><name>X</name></set> shape and
        // the older bare <set>X</set> one.
        if (fields.Contains("set") && (overwrite || !HasValue(root, "set")))
        {
            changed |= SetCollection(root, (await EnsureDetailsAsync().ConfigureAwait(false))?.Collection);
        }

        if (fields.Contains("country") && (overwrite || !HasValue(root, "country")))
        {
            changed |= SetMany(root, "country", (await EnsureDetailsAsync().ConfigureAwait(false))?.Countries);
        }

        // TMDB keywords as tags: add-only,
        // whatever Overwrite says. A keyword the item already has in any
        // case is skipped, so tags from the folder mappings or typed by hand
        // are never duplicated, replaced or removed - and nothing records
        // which tags came from here: Jellyfin's DB and the NFO stay the only
        // places tags live. Checked against the NFO and the DB separately,
        // since either can be missing one the other has.
        var dbTagsChanged = false;
        var dbTags = (item.Tags ?? Array.Empty<string>()).ToList();
        if (fields.Contains("tag"))
        {
            var d = await EnsureDetailsAsync().ConfigureAwait(false);
            if (d?.Keywords is { Count: > 0 })
            {
                var nfoTags = root.Elements("tag").Select(e => e.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var keyword in d.Keywords)
                {
                    if (nfoTags.Add(keyword))
                    {
                        root.Add(new XElement("tag", keyword));
                        changed = true;
                    }

                    if (!dbTags.Contains(keyword, StringComparer.OrdinalIgnoreCase))
                    {
                        dbTags.Add(keyword);
                        dbTagsChanged = true;
                    }
                }
            }
        }

        if (dbTagsChanged && !changed)
        {
            // The NFO already had every keyword; only the DB was behind.
            item.Tags = dbTags.ToArray();
            await libraryManager.UpdateItemsAsync([item], item.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
            logger?.LogInformation("TmdbEnrichmentService: added TMDB keyword tags to the DB for \"{ItemName}\"", item.Name);
            return (true, $"Added TMDB keyword tags (TMDB id {tmdbId}).", false);
        }

        if (!changed)
        {
            var reason = fetchAttempted && details is null
                ? "The TMDB lookup failed - check the API key is valid, or this TMDB id doesn't exist."
                : overwrite
                    ? "Nothing changed - the selected fields already match TMDB, or TMDB has nothing for them."
                    : "Nothing to do - every selected field already had a value (check Overwrite to replace them), "
                      + "or TMDB had nothing for the ones that were missing.";
            return (false, reason, fetchAttempted && details is null);
        }

        try
        {
            SafeFileWriter.Replace(path, temp => doc.Save(temp));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            var reason = $"Failed to write {path}: {ex.Message}";
            logger?.LogWarning(ex, "TmdbEnrichmentService: failed to write {Path}", path);
            return (false, reason, true);
        }

        if (dbTagsChanged)
        {
            // Only after the NFO save worked, so a failed write leaves the DB alone too.
            item.Tags = dbTags.ToArray();
            await libraryManager.UpdateItemsAsync([item], item.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }

        logger?.LogInformation("TmdbEnrichmentService: enriched {Path} from TMDB id {TmdbId}", path, tmdbId);
        return (true, $"Enriched from TMDB id {tmdbId}.", false);
    }

    /// <summary>
    /// Which of <paramref name="fields"/> are empty in an NFO: what a
    /// gap-fill run would ask TMDB for. "tag" (TMDB keywords) is never
    /// counted, since keywords are only ever added.
    /// </summary>
    /// <param name="root">The NFO's root element.</param>
    /// <param name="fields">The selected fields.</param>
    /// <returns>The empty ones, in the order given.</returns>
    internal static List<string> MissingFields(XElement root, IReadOnlyList<string> fields) =>
        fields.Where(f => f switch
        {
            "tag" => false,
            "actor" => !root.Elements("actor").Any(),
            "rating" => !HasRating(root),
            _ => !HasValue(root, f),
        }).ToList();

    private static bool HasValue(XElement root, string name) =>
        root.Elements(name).Any(e => !string.IsNullOrWhiteSpace(e.Value));

    private static bool HasRating(XElement root) =>
        double.TryParse(root.Element("rating")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) && rating > 0;

    /// <summary>
    /// Sets the single element <paramref name="name"/> to
    /// <paramref name="value"/>.
    /// </summary>
    /// <returns><see langword="false"/> when TMDB has nothing or the NFO already says the same.</returns>
    private static bool SetSingle(XElement root, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var element = root.Element(name);
        if (element is null)
        {
            root.Add(new XElement(name, value));
            return true;
        }

        if (string.Equals(element.Value.Trim(), value.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        element.Value = value;
        return true;
    }

    /// <summary>
    /// Replaces every <paramref name="name"/> element with
    /// <paramref name="values"/>, in order.
    /// </summary>
    /// <returns><see langword="false"/> when TMDB has none or the NFO already lists exactly these.</returns>
    private static bool SetMany(XElement root, string name, IReadOnlyList<string>? values)
    {
        if (values is not { Count: > 0 })
        {
            return false;
        }

        var current = root.Elements(name).Select(e => e.Value.Trim()).Where(v => v.Length > 0);
        if (current.SequenceEqual(values.Select(v => v.Trim()), StringComparer.Ordinal))
        {
            return false;
        }

        foreach (var existing in root.Elements(name).ToList())
        {
            existing.Remove();
        }

        foreach (var value in values)
        {
            root.Add(new XElement(name, value));
        }

        return true;
    }

    /// <summary>
    /// Replaces the cast. The same names and roles in the same order count
    /// as no change, so an existing cast (with its thumbnails) is kept.
    /// </summary>
    private static bool SetActors(XElement root, IReadOnlyList<TmdbCastMember>? cast)
    {
        if (cast is not { Count: > 0 })
        {
            return false;
        }

        var current = root.Elements("actor")
            .Select(a => (Name: (a.Element("name")?.Value ?? string.Empty).Trim(), Role: (a.Element("role")?.Value ?? string.Empty).Trim()));
        if (current.SequenceEqual(cast.Select(c => (Name: c.Name.Trim(), Role: c.Role.Trim()))))
        {
            return false;
        }

        foreach (var existing in root.Elements("actor").ToList())
        {
            existing.Remove();
        }

        for (var i = 0; i < cast.Count; i++)
        {
            root.Add(
                new XElement(
                    "actor",
                    new XElement("name", cast[i].Name),
                    new XElement("role", cast[i].Role),
                    new XElement("type", "Actor"),
                    new XElement("sortorder", i)));
        }

        return true;
    }

    /// <summary>
    /// Sets &lt;rating&gt;; the same number written differently (7.5 and
    /// 7.50) counts as no change.
    /// </summary>
    private static bool SetRating(XElement root, double? rating)
    {
        if (rating is not > 0)
        {
            return false;
        }

        var text = rating.Value.ToString("0.0##", CultureInfo.InvariantCulture);
        var element = root.Element("rating");
        if (element is not null
            && double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var current)
            && Math.Abs(current - double.Parse(text, CultureInfo.InvariantCulture)) < 0.0005)
        {
            return false;
        }

        return SetSingle(root, "rating", text);
    }

    /// <summary>
    /// Sets &lt;set&gt; (the movie's collection) in the modern
    /// &lt;set&gt;&lt;name&gt;…&lt;/name&gt;&lt;/set&gt; shape; an existing
    /// one with the same name, in either shape, counts as no change.
    /// </summary>
    private static bool SetCollection(XElement root, string? collection)
    {
        if (string.IsNullOrWhiteSpace(collection))
        {
            return false;
        }

        var element = root.Element("set");
        var current = element?.Element("name")?.Value ?? element?.Value;
        if (current is not null && string.Equals(current.Trim(), collection.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        element?.Remove();
        root.Add(new XElement("set", new XElement("name", collection)));
        return true;
    }

    private sealed record TmdbCastMember(string Name, string Role);

    private sealed record TmdbDetails(
        List<string> Studios,
        List<string> Genres,
        string? Overview,
        double? Rating,
        string? ReleaseDate,
        List<TmdbCastMember> Cast,
        string? OriginalTitle,
        string? Tagline,
        string? Certification,
        string? Status,
        string? Collection,
        List<string> Countries,
        List<string> Keywords);

    private static async Task<TmdbDetails?> FetchDetailsAsync(
        HttpClient httpClient,
        string tmdbId,
        bool isMovie,
        string apiKey,
        string? language,
        string? country,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        var kindPath = isMovie ? "movie" : "tv";
        // append_to_response pulls credits (cast), the region-rated
        // certification (release_dates for movies, content_ratings for tv)
        // and keywords into the same response instead of extra round-trips.
        var appendTo = isMovie ? "credits,release_dates,keywords" : "credits,content_ratings,keywords";
        var url = $"{TmdbApiBase}/{kindPath}/{Uri.EscapeDataString(tmdbId)}"
            + $"?api_key={Uri.EscapeDataString(apiKey)}&append_to_response={appendTo}";
        if (!string.IsNullOrWhiteSpace(language))
        {
            url += $"&language={Uri.EscapeDataString(language.Trim())}";
        }

        var json = await TmdbHttp.GetJsonObjectAsync(httpClient, url, cancellationToken, logger).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return ParseDetails(json.Value, isMovie, country);
        }
        catch (InvalidOperationException ex)
        {
            // A field of an unexpected JSON type: the same as a failed lookup.
            logger?.LogWarning("TMDB details for id {TmdbId} were not in the expected shape: {Message}", tmdbId, ex.Message);
            return null;
        }
    }

    private static TmdbDetails ParseDetails(JsonElement root, bool isMovie, string? country)
    {

        var studios = root.TryGetProperty("production_companies", out var companies) && companies.ValueKind == JsonValueKind.Array
            ? companies.EnumerateArray()
                .Select(c => c.TryGetProperty("name", out var n) ? n.GetString() : null)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList()
            : [];

        var genres = root.TryGetProperty("genres", out var genresElement) && genresElement.ValueKind == JsonValueKind.Array
            ? genresElement.EnumerateArray()
                .Select(g => g.TryGetProperty("name", out var n) ? n.GetString() : null)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList()
            : [];

        var overview = root.TryGetProperty("overview", out var overviewElement) ? overviewElement.GetString() : null;

        double? rating = root.TryGetProperty("vote_average", out var ratingElement) && ratingElement.ValueKind == JsonValueKind.Number
            ? ratingElement.GetDouble()
            : null;

        var dateField = isMovie ? "release_date" : "first_air_date";
        var releaseDate = root.TryGetProperty(dateField, out var dateElement) ? dateElement.GetString() : null;

        var cast = new List<TmdbCastMember>();
        if (root.TryGetProperty("credits", out var creditsElement)
            && creditsElement.TryGetProperty("cast", out var castElement)
            && castElement.ValueKind == JsonValueKind.Array)
        {
            cast = castElement.EnumerateArray()
                .Take(MaxActors)
                .Select(c =>
                {
                    var name = c.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var role = c.TryGetProperty("character", out var r) ? r.GetString() : null;
                    return string.IsNullOrWhiteSpace(name) ? null : new TmdbCastMember(name!, role ?? string.Empty);
                })
                .Where(c => c is not null)
                .Select(c => c!)
                .ToList();
        }

        var originalTitleField = isMovie ? "original_title" : "original_name";
        var originalTitle = root.TryGetProperty(originalTitleField, out var originalTitleElement)
            ? originalTitleElement.GetString()
            : null;

        var tagline = root.TryGetProperty("tagline", out var taglineElement) ? taglineElement.GetString() : null;

        var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() : null;

        // The age rating for the title's country, else the US one.
        string? certification = null;
        foreach (var wanted in new[] { country?.Trim().ToUpperInvariant(), "US" })
        {
            if (string.IsNullOrEmpty(wanted))
            {
                continue;
            }

            certification = isMovie ? MovieCertification(root, wanted) : TvRating(root, wanted);
            if (!string.IsNullOrWhiteSpace(certification))
            {
                break;
            }
        }

        string? collection = null;
        if (isMovie
            && root.TryGetProperty("belongs_to_collection", out var collectionElement)
            && collectionElement.ValueKind == JsonValueKind.Object
            && collectionElement.TryGetProperty("name", out var collectionNameElement))
        {
            collection = collectionNameElement.GetString();
        }

        var countries = root.TryGetProperty("production_countries", out var countriesElement) && countriesElement.ValueKind == JsonValueKind.Array
            ? countriesElement.EnumerateArray()
                .Select(c => c.TryGetProperty("name", out var n) ? n.GetString() : null)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList()
            : [];

        // Keywords sit under "keywords" for movies but "results" for TV.
        var keywords = new List<string>();
        if (root.TryGetProperty("keywords", out var keywordsElement)
            && keywordsElement.TryGetProperty(isMovie ? "keywords" : "results", out var keywordList)
            && keywordList.ValueKind == JsonValueKind.Array)
        {
            keywords = keywordList.EnumerateArray()
                .Select(k => k.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new TmdbDetails(
            studios,
            genres,
            overview,
            rating,
            releaseDate,
            cast,
            originalTitle,
            tagline,
            certification,
            status,
            collection,
            countries,
            keywords);
    }

    private static string? MovieCertification(JsonElement root, string country)
    {
        if (!root.TryGetProperty("release_dates", out var releaseDates)
            || !releaseDates.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in results.EnumerateArray())
        {
            if (entry.TryGetProperty("iso_3166_1", out var code) && code.GetString() == country
                && entry.TryGetProperty("release_dates", out var dates)
                && dates.ValueKind == JsonValueKind.Array)
            {
                return dates.EnumerateArray()
                    .Select(d => d.TryGetProperty("certification", out var c) ? c.GetString() : null)
                    .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            }
        }

        return null;
    }

    private static string? TvRating(JsonElement root, string country)
    {
        if (!root.TryGetProperty("content_ratings", out var contentRatings)
            || !contentRatings.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in results.EnumerateArray())
        {
            if (entry.TryGetProperty("iso_3166_1", out var code) && code.GetString() == country
                && entry.TryGetProperty("rating", out var rating)
                && !string.IsNullOrWhiteSpace(rating.GetString()))
            {
                return rating.GetString();
            }
        }

        return null;
    }
}
