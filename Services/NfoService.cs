using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Reads and surgically patches the NFO file that corresponds to a
/// Movie/Series/Episode item, independent of Jellyfin's own built-in NFO
/// saver/reader pipeline.
///
/// Why not just rely on Jellyfin's own saver (enabling "Nfo" under a
/// library's Metadata savers setting)? Two problems: first, even with that
/// setting on,
/// Jellyfin only actually writes an NFO during a genuine metadata refresh
/// pass for an item - a plain library scan for new/changed files never
/// touches existing, unchanged items, and "Default" refresh mode can skip
/// the save step entirely if Jellyfin decides nothing needs updating.
/// Second, even when it *does* run, Jellyfin's saver rewrites the entire
/// NFO (title, plot, cast, everything) from its own in-memory item state -
/// overkill, and riskier, for what should be a one-field tag sync that
/// leaves every hand-maintained field alone. This patches only the
/// &lt;tag&gt; elements and nothing else, and triggers on our own schedule
/// (every tag apply/remove), not whenever Jellyfin's refresh pipeline
/// happens to decide to run.
/// </summary>
public static class NfoService
{
    /// <summary>
    /// The NFO files Jellyfin 10.11 reads for this item, in the order it
    /// checks them (its MovieNfoProvider/MovieNfoSaver, SeriesNfoProvider
    /// and EpisodeNfoProvider):
    /// <list type="bullet">
    /// <item>A movie: <c>VIDEO_TS/VIDEO_TS.nfo</c> for a DVD folder, then
    /// <c>movie.nfo</c> unless several movies share the folder, then
    /// <c>&lt;folder name&gt;.nfo</c> for a DVD or Blu-ray folder or
    /// <c>&lt;video name&gt;.nfo</c> otherwise (Radarr's default).</item>
    /// <item>A show: <c>tvshow.nfo</c> in its folder.</item>
    /// <item>An episode: <c>&lt;video name&gt;.nfo</c>.</item>
    /// </list>
    /// Other kinds (seasons, music, home videos) have none here.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The candidate paths, first choice first; empty for an unsupported kind.</returns>
    public static IEnumerable<string> NfoCandidates(BaseItem item)
    {
        if (string.IsNullOrEmpty(item.Path))
        {
            yield break;
        }

        switch (item)
        {
            case Series series:
                yield return Path.Combine(series.Path, "tvshow.nfo");
                break;

            case Episode episode:
                yield return Path.ChangeExtension(episode.Path, ".nfo");
                break;

            case Movie movie:
                // The movie's own folder: for a DVD or Blu-ray rip, the
                // folder itself rather than the folder it sits in.
                var folder = movie.ContainingFolderPath;
                var disc = !movie.IsPlaceHolder && movie.VideoType is VideoType.Dvd or VideoType.BluRay;
                if (movie.VideoType == VideoType.Dvd && !movie.IsPlaceHolder)
                {
                    yield return Path.Combine(folder, "VIDEO_TS", "VIDEO_TS.nfo");
                }

                if (!movie.IsInMixedFolder)
                {
                    yield return Path.Combine(folder, "movie.nfo");
                }

                yield return disc
                    ? Path.Combine(folder, Path.GetFileName(folder) + ".nfo")
                    : Path.ChangeExtension(movie.Path, ".nfo");
                break;
        }
    }

    /// <summary>
    /// Where Jellyfin's own NFO saver would write this item's NFO: the first
    /// of <see cref="NfoCandidates"/>. Returns the path whether or not the
    /// file exists; see <see cref="ResolveExistingNfoPath"/> for the one to
    /// read and change.
    /// </summary>
    /// <param name="item">The item to resolve an NFO path for.</param>
    /// <returns>The NFO path, or null for an unsupported kind.</returns>
    public static string? ResolveNfoPath(BaseItem item) => NfoCandidates(item).FirstOrDefault();

    /// <summary>
    /// The item's TMDB id: Jellyfin's cached provider id first (instant),
    /// then the NFO's own &lt;uniqueid type="tmdb"&gt; or &lt;tmdbid&gt;.
    /// The cache is only filled by a metadata refresh, so an NFO can carry
    /// an id the cache does not know yet.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="nfoRoot">The item's NFO root element, when already loaded; otherwise the NFO is read here.</param>
    /// <returns>The TMDB id, or null when neither source has one.</returns>
    public static string? ResolveTmdbId(BaseItem item, XElement? nfoRoot = null)
    {
        var tmdbId = item.GetProviderId(MetadataProvider.Tmdb);
        if (!string.IsNullOrEmpty(tmdbId))
        {
            return tmdbId;
        }

        if (nfoRoot is null)
        {
            var path = ResolveExistingNfoPath(item);
            if (path is null)
            {
                return null;
            }

            try
            {
                nfoRoot = XDocument.Load(path).Root;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                return null;
            }

            if (nfoRoot is null)
            {
                return null;
            }
        }

        tmdbId = nfoRoot.Elements("uniqueid")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim();
        if (string.IsNullOrEmpty(tmdbId))
        {
            tmdbId = nfoRoot.Element("tmdbid")?.Value?.Trim();
        }

        return string.IsNullOrEmpty(tmdbId) ? null : tmdbId;
    }

    /// <summary>
    /// The NFO file this item actually has: the first of
    /// <see cref="NfoCandidates"/> that exists, the same one Jellyfin reads.
    /// This is the file every read and change uses, so a second NFO is
    /// never created beside an existing one. This plugin never creates an
    /// NFO from scratch - an item with no NFO yet is simply skipped, since
    /// inventing one would mean fabricating fields (plot, cast, ...) this
    /// plugin has no real data for.
    /// </summary>
    /// <param name="item">The item to resolve an existing NFO path for.</param>
    /// <returns>The NFO path, or null if unsupported or no file exists yet.</returns>
    public static string? ResolveExistingNfoPath(BaseItem item) => NfoCandidates(item).FirstOrDefault(File.Exists);

    /// <summary>
    /// Reads the raw NFO text for this item, for the config page's "Read
    /// NFO" viewer. Never throws - a missing file, unsupported item kind,
    /// or unreadable file all just mean "nothing to show", same
    /// supplementary contract every other lookup in this plugin follows.
    /// </summary>
    /// <param name="item">The item to read the NFO for.</param>
    /// <returns>The raw file contents, or null if unavailable.</returns>
    public static string? TryReadRaw(BaseItem item)
    {
        var path = ResolveExistingNfoPath(item);
        if (path is null)
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="raw"/> verbatim over this item's existing NFO
    /// file, for the config page's manual NFO editor - admin-authored, so
    /// unlike <see cref="TrySyncTags"/> this doesn't attempt to preserve or
    /// merge anything; it's a straight overwrite of what was there. Only
    /// ever touches an NFO that already exists (same scope decision as
    /// every other method here - this plugin never invents one from
    /// scratch). Validates <paramref name="raw"/> parses as well-formed XML
    /// *before* writing anything - a parse failure returns the error
    /// message instead of corrupting the file with a typo'd save.
    /// </summary>
    /// <param name="item">The item whose NFO should be overwritten.</param>
    /// <param name="raw">The new NFO file contents, written exactly as given.</param>
    /// <param name="logger">Optional - logs the write outcome, same as <see cref="TrySyncTags"/>.</param>
    /// <returns>
    /// <c>null</c> on success; otherwise a human-readable reason it failed
    /// (no existing NFO, malformed XML, or a read/write error) suitable for
    /// showing directly to the admin.
    /// </returns>
    public static string? TryWriteRaw(BaseItem item, string raw, ILogger? logger = null)
    {
        var path = ResolveExistingNfoPath(item);
        if (path is null)
        {
            return "No existing NFO file to overwrite for this item.";
        }

        try
        {
            // Parsed and discarded - this is purely a validity check before
            // committing to disk. XDocument.Parse (not Load) since raw is
            // already in memory, not re-read from the file we're about to
            // replace.
            XDocument.Parse(raw);
        }
        catch (System.Xml.XmlException ex)
        {
            logger?.LogWarning(ex, "NfoService.TryWriteRaw: rejected malformed XML for {Path}", path);
            return "That's not well-formed XML: " + ex.Message;
        }

        try
        {
            SafeFileWriter.Replace(path, temp => File.WriteAllText(temp, raw));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "NfoService.TryWriteRaw: failed to write {Path}", path);
            return "Failed to write the file: " + ex.Message;
        }

        logger?.LogInformation("NfoService.TryWriteRaw: overwrote {Path} with admin-edited content", path);
        return null;
    }

    /// <summary>
    /// Adds or removes <paramref name="tagNames"/> as &lt;tag&gt; elements
    /// in this item's NFO, leaving every other field untouched. Idempotent:
    /// adding skips a tag already present, removing skips one that isn't -
    /// matches <c>TagSyncEngine</c>'s own DB-side idempotence exactly, so
    /// running the same mapping repeatedly is still a no-op the second time
    /// on both sides.
    /// </summary>
    /// <param name="item">The item whose NFO should be patched.</param>
    /// <param name="tagNames">The tags to add or remove, together.</param>
    /// <param name="remove"><c>true</c> to strip these tags; <c>false</c> to add them.</param>
    /// <param name="logger">
    /// Optional - when given, logs exactly what happened for this item at
    /// Debug level (resolved path, skip reason, or write confirmation),
    /// and the real exception at Warning level on a failed read/write.
    /// This is how to tell apart the causes of a tag missing from an NFO
    /// after a run (no NFO, permission denied, something else overwriting
    /// the file afterwards).
    /// </param>
    /// <returns>
    /// <c>true</c> if the NFO existed, was supported, and was actually
    /// changed; <c>false</c> otherwise (no NFO, unsupported kind, already
    /// matched the target state, or the file couldn't be read/written).
    /// </returns>
    public static bool TrySyncTags(BaseItem item, IReadOnlyList<string> tagNames, bool remove, ILogger? logger = null)
    {
        var path = ResolveExistingNfoPath(item);
        if (path is null)
        {
            logger?.LogDebug(
                "NfoService.TrySyncTags: skipping \"{ItemName}\" ({ItemId}) - no NFO file at {Candidates}",
                item.Name,
                item.Id,
                string.Join(", ", NfoCandidates(item).DefaultIfEmpty("(unsupported item kind)")));
            return false;
        }

        if (tagNames.Count == 0)
        {
            return false;
        }

        XDocument doc;
        try
        {
            // Deliberately NOT LoadOptions.PreserveWhitespace: preserving
            // the original whitespace meant removing an element left its
            // own surrounding indentation/newline text nodes behind as
            // orphaned blank lines, and a newly-added element got appended
            // with zero indentation of its own, jammed onto one line right
            // before the closing tag - both compounding worse on every
            // repeated add/remove. Loading without it discards insignificant
            // whitespace on read, and Save()'s own default formatting
            // re-indents the whole file consistently on write - the file's
            // exact original formatting isn't preserved byte-for-byte
            // anymore, but it's never left in a half-mangled state either.
            doc = XDocument.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Malformed or unreadable - don't risk making it worse by
            // writing a reconstructed document over it.
            logger?.LogWarning(ex, "NfoService.TrySyncTags: failed to read {Path} for \"{ItemName}\"", path, item.Name);
            return false;
        }

        var root = doc.Root;
        if (root is null)
        {
            logger?.LogWarning("NfoService.TrySyncTags: {Path} has no root element - skipping", path);
            return false;
        }

        var changed = false;
        foreach (var tagName in tagNames)
        {
            var existing = root.Elements("tag")
                .FirstOrDefault(e => string.Equals(e.Value.Trim(), tagName, StringComparison.OrdinalIgnoreCase));

            if (remove)
            {
                if (existing is not null)
                {
                    existing.Remove();
                    changed = true;
                }
            }
            else if (existing is null)
            {
                root.Add(new XElement("tag", tagName));
                changed = true;
            }
        }

        if (!changed)
        {
            logger?.LogDebug(
                "NfoService.TrySyncTags: {Path} already matched the target state for tag(s) [{Tags}] (remove={Remove}) - no write needed",
                path,
                string.Join(", ", tagNames),
                remove);
            return false;
        }

        try
        {
            SafeFileWriter.Replace(path, temp => doc.Save(temp));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "NfoService.TrySyncTags: failed to WRITE {Path} for \"{ItemName}\"", path, item.Name);
            return false;
        }

        logger?.LogInformation(
            "NfoService.TrySyncTags: patched {Path} - tag(s) [{Tags}] {Action}",
            path,
            string.Join(", ", tagNames),
            remove ? "removed" : "added");
        return true;
    }
}
