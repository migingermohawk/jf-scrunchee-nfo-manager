using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Path checks shared by the endpoints, the folder walker and the
/// item-added watcher: whether a path lies under a folder, and whether a
/// path given to an endpoint lies inside one of the server's libraries.
/// </summary>
internal static class LibraryPaths
{
    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="folder"/> itself
    /// or lies underneath it. Compares whole path segments, so
    /// <c>/media/Movies</c> is under <c>/media</c> but not under
    /// <c>/med</c>, and <c>/media/Movies2</c> is not under
    /// <c>/media/Movies</c>.
    /// </summary>
    /// <param name="path">The path to test.</param>
    /// <param name="folder">The folder it may be under.</param>
    /// <returns><see langword="true"/> when <paramref name="path"/> is the folder or inside it.</returns>
    public static bool IsUnder(string path, string folder)
    {
        var p = Normalize(path);
        var f = Normalize(folder);
        return p.Equals(f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every folder configured as a library location on this server.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <returns>The library locations, without duplicates, sorted.</returns>
    public static List<string> GetLocations(ILibraryManager libraryManager) =>
        libraryManager.GetVirtualFolders()
            .SelectMany(f => f.Locations)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Resolves <paramref name="path"/> to a full path (so <c>..</c> and
    /// relative parts cannot step outside) and checks it lies inside one
    /// of the library locations.
    /// </summary>
    /// <param name="path">A path sent to an endpoint.</param>
    /// <param name="locations">The library locations (<see cref="GetLocations"/>).</param>
    /// <param name="fullPath">The resolved full path, when inside a library.</param>
    /// <returns><see langword="true"/> when the path is inside a library.</returns>
    public static bool TryResolveInsideLibrary(string? path, IReadOnlyCollection<string> locations, out string fullPath)
    {
        fullPath = string.Empty;
        if (!TryGetFullPath(path, out var full))
        {
            return false;
        }

        if (!locations.Any(loc => IsUnder(full, loc)))
        {
            return false;
        }

        fullPath = full;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a folder above at least one
    /// library location: the folder picker may list these so an admin can
    /// walk down from a shared parent into the libraries.
    /// </summary>
    /// <param name="path">A resolved full path.</param>
    /// <param name="locations">The library locations.</param>
    /// <returns><see langword="true"/> when some library lies under it.</returns>
    public static bool IsAboveLibrary(string path, IReadOnlyCollection<string> locations) =>
        locations.Any(loc => IsUnder(loc, path));

    /// <summary>
    /// The libraries a mapping on <paramref name="folder"/> reaches: those
    /// with a location under it (the folder is above them) or containing
    /// it (the folder is inside them).
    /// </summary>
    /// <param name="folder">A resolved full path.</param>
    /// <param name="libraries">The server's libraries.</param>
    /// <returns>The libraries it covers, in the order given.</returns>
    public static List<VirtualFolderInfo> LibrariesCovering(string folder, IEnumerable<VirtualFolderInfo> libraries) =>
        libraries
            .Where(l => (l.Locations ?? []).Any(loc => IsUnder(loc, folder) || IsUnder(folder, loc)))
            .ToList();

    /// <summary>
    /// Resolves a path to its full form; fails for empty or malformed input.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="fullPath">The full path.</param>
    /// <returns><see langword="true"/> when it could be resolved.</returns>
    public static bool TryGetFullPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(path.Trim());
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// The longest folder shared by every library location, as a starting
    /// point for the folder picker; <see langword="null"/> when they share
    /// none (for example libraries on different drives).
    /// </summary>
    /// <param name="locations">The library locations.</param>
    /// <returns>The common folder, or <see langword="null"/>.</returns>
    public static string? FindCommonRoot(IReadOnlyList<string> locations)
    {
        if (locations.Count == 0)
        {
            return null;
        }

        if (locations.Count == 1)
        {
            return Directory.Exists(locations[0]) ? locations[0] : null;
        }

        var segments = locations.Select(l => l.Replace('\\', '/').Split('/')).ToList();
        var shortest = segments.Min(s => s.Length);
        var common = new List<string>();
        for (var i = 0; i < shortest; i++)
        {
            var segment = segments[0][i];
            if (!segments.All(s => string.Equals(s[i], segment, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            common.Add(segment);
        }

        // At least one named folder beyond the root (["", "media"], not just
        // [""] or ["C:"]): the bare filesystem root is too broad a start.
        if (common.Count < 2)
        {
            return null;
        }

        var root = string.Join('/', common);
        return Directory.Exists(root) ? root : null;
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
}
