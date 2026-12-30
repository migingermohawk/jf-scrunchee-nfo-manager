using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// What a mapping would change if it ran now, for the page's Preview
/// button. Reads the library, NFO files and picture sizes only: nothing is
/// written, and TMDB is never asked.
/// </summary>
internal static class MappingPreview
{
    private const int MaxExamples = 10;

    private static readonly Dictionary<string, string> FieldNames = new(StringComparer.Ordinal)
    {
        ["studio"] = "studio",
        ["genre"] = "genres",
        ["plot"] = "plot",
        ["outline"] = "outline",
        ["tagline"] = "tagline",
        ["rating"] = "rating",
        ["premiered"] = "premiere date",
        ["status"] = "status",
        ["mpaa"] = "age rating",
        ["originaltitle"] = "original title",
        ["actor"] = "cast",
        ["set"] = "collection",
        ["country"] = "country",
        ["tag"] = "keywords as tags",
    };

    private static readonly Dictionary<string, string> ArtworkNames = new(StringComparer.Ordinal)
    {
        ["poster"] = "posters",
        ["fanart"] = "fanart",
        ["seasonposter"] = "season posters",
    };

    /// <summary>
    /// The titles a tag mapping would add its tags to (or take them off).
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mapping">The mapping.</param>
    /// <returns>A summary and examples.</returns>
    public static (string Summary, List<string> Lines) ForTags(ILibraryManager libraryManager, FolderTagMapping mapping)
    {
        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, mapping.FolderPath);
        if (resolved is null)
        {
            return (NothingFound, []);
        }

        var items = resolved.Value.Items;
        var remove = mapping.Action == "Remove";
        var would = items.Where(i =>
        {
            var tags = i.Tags ?? [];
            return remove
                ? mapping.TagNames.Any(t => tags.Contains(t, StringComparer.OrdinalIgnoreCase))
                : mapping.TagNames.Any(t => !tags.Contains(t, StringComparer.OrdinalIgnoreCase));
        }).ToList();

        if (would.Count == 0)
        {
            return (remove ? "Nothing to change: no title here has these tags." : "Nothing to change: every title here already has these tags.", []);
        }

        var summary = remove
            ? $"Would take the tags off {Count(would.Count)} of {Titles(items.Count)}."
            : $"Would tag {Count(would.Count)} of {Titles(items.Count)}.";
        return (summary, Examples(would.Select(Describe)));
    }

    /// <summary>
    /// The titles an enrichment mapping would look up: with gap-fill, those
    /// whose NFO has an empty selected field; with Overwrite, every title
    /// with an NFO (only what differs from TMDB is then changed).
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mapping">The mapping.</param>
    /// <returns>A summary and examples.</returns>
    public static (string Summary, List<string> Lines) ForEnrichment(ILibraryManager libraryManager, FolderEnrichmentMapping mapping)
    {
        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, mapping.FolderPath);
        if (resolved is null)
        {
            return (NothingFound, []);
        }

        var titles = resolved.Value.Items.Where(i => i is Movie or Series).ToList();
        var withNfo = titles
            .Select(i => (Item: i, Nfo: NfoService.ResolveExistingNfoPath(i)))
            .Where(x => x.Nfo is not null)
            .ToList();
        var noNfo = titles.Count - withNfo.Count;
        var skippedLine = noNfo switch
        {
            0 => null,
            1 => "1 title has no NFO file and is skipped.",
            _ => $"{Count(noNfo)} titles have no NFO file and are skipped.",
        };

        if (mapping.Overwrite)
        {
            var lines = Examples(withNfo.Select(x => Describe(x.Item)));
            AddIfSet(lines, skippedLine);
            return ($"Would compare {Titles(withNfo.Count)} with TMDB and change only what differs.", lines);
        }

        var gaps = new List<string>();
        foreach (var (item, nfo) in withNfo)
        {
            XElement? root;
            try
            {
                root = XDocument.Load(nfo!).Root;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                continue;
            }

            if (root is null)
            {
                continue;
            }

            var missing = TmdbEnrichmentService.MissingFields(root, mapping.Fields);
            if (missing.Count > 0)
            {
                gaps.Add($"{Describe(item)}: {string.Join(", ", missing.Select(f => FieldNames.GetValueOrDefault(f, f)))}");
            }
        }

        var keywordsNote = mapping.Fields.Contains("tag") ? " Keywords are looked up for every title." : string.Empty;
        var summary = gaps.Count == 0
            ? $"No empty fields in {Titles(withNfo.Count)}.{keywordsNote}"
            : $"{Count(gaps.Count)} of {Titles(withNfo.Count)}: empty fields to fill from TMDB.{keywordsNote}";
        var result = Examples(gaps);
        AddIfSet(result, skippedLine);
        return (summary, result);
    }

    /// <summary>
    /// The pictures an artwork mapping would shrink: those over their
    /// target (poster or fanart, by shape), in the folders it covers.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="encoder">Reads picture sizes.</param>
    /// <param name="mapping">The mapping.</param>
    /// <returns>A summary and examples.</returns>
    public static (string Summary, List<string> Lines) ForArtwork(ILibraryManager libraryManager, IImageEncoder encoder, FolderImageResizeMapping mapping)
    {
        var libraries = libraryManager.GetVirtualFolders();
        var skippedLibraries = LibraryPaths.TryGetFullPath(mapping.FolderPath, out var full)
            ? LibraryPaths.LibrariesCovering(full, libraries).Where(ImageResizeEngine.IsSkippedLibrary).Select(l => l.Name).ToList()
            : new List<string>();
        var skippedLine = skippedLibraries.Count > 0
            ? $"Skipped: {string.Join(", ", skippedLibraries)} (home videos and photos)."
            : null;
        var fetchLine = mapping.ArtworkFields.Count > 0
            ? $"Fetches {string.Join(", ", mapping.ArtworkFields.Select(f => ArtworkNames.GetValueOrDefault(f, f)))} from TMDB first, replacing what is there."
            : null;

        var resolved = FolderItemWalker.GetItemsUnderFolder(libraryManager, mapping.FolderPath);
        if (resolved is null)
        {
            return (NothingFound, []);
        }

        var skippedLocations = ImageResizeEngine.GetSkippedLocations(libraries);
        var items = resolved.Value.Items.Where(i => ImageResizeEngine.IsArtworkItem(i, skippedLocations)).ToList();
        var posterBytes = mapping.TargetSizeKb * 1024L;
        var fanartBytes = mapping.FanartTargetSizeKb * 1024L;
        var smallest = Math.Min(posterBytes, fanartBytes);

        var over = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in items.Select(ImageResizeEngine.GetItemDirectory).Where(d => d is not null && seen.Add(d)))
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files.Where(f => ImageResizeService.SupportedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
            {
                long size;
                try
                {
                    size = new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    continue;
                }

                if (size <= smallest)
                {
                    continue;
                }

                long target;
                try
                {
                    target = ImageResizeService.IsPortrait(encoder.GetImageSize(file)) ? posterBytes : fanartBytes;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
                {
                    continue;
                }

                if (size > target)
                {
                    over.Add($"{Relative(mapping.FolderPath, file)}: {ImageResizeService.FormatBytes(size)}, target {ImageResizeService.FormatBytes(target)}");
                }
            }
        }

        var summary = over.Count == 0
            ? $"Nothing to shrink: every picture of {Titles(items.Count)} is within its target."
            : over.Count == 1
                ? $"1 picture is over its target, in {Titles(items.Count)}."
                : $"{Count(over.Count)} pictures are over their target, in {Titles(items.Count)}.";
        var lines = Examples(over);
        AddIfSet(lines, fetchLine);
        AddIfSet(lines, skippedLine);
        return (summary, lines);
    }

    private const string NothingFound = "Nothing in that folder is in a library.";

    private static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private static string Titles(int n) => n == 1 ? "1 title" : $"{Count(n)} titles";

    private static List<string> Examples(IEnumerable<string> all)
    {
        var list = all.ToList();
        var shown = list.Take(MaxExamples).ToList();
        if (list.Count > MaxExamples)
        {
            shown.Add($"… and {Count(list.Count - MaxExamples)} more.");
        }

        return shown;
    }

    private static void AddIfSet(List<string> lines, string? line)
    {
        if (line is not null)
        {
            lines.Add(line);
        }
    }

    private static string Describe(BaseItem item) => item switch
    {
        Episode e => $"{e.SeriesName} · {e.Name}",
        Season s => $"{s.SeriesName} · {s.Name}",
        _ => item.ProductionYear is int year ? $"{item.Name} ({year})" : item.Name ?? string.Empty,
    };

    private static string Relative(string folder, string file)
    {
        var relative = Path.GetRelativePath(folder, file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative;
    }
}
