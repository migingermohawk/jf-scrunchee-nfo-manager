using System;
using System.IO;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Writes NFOs and pictures without ever leaving one half-written: the new
/// content goes to a hidden temporary file in the same folder, which is
/// flushed to disk and then replaces the file in one step. A crash, a full
/// disk or a cancel part-way through leaves the old file as it was.
/// </summary>
internal static class SafeFileWriter
{
    /// <summary>
    /// Replaces <paramref name="path"/> with what <paramref name="write"/>
    /// writes. <paramref name="write"/> is given the temporary file's path.
    /// The new file keeps the old one's permissions. If writing fails,
    /// <paramref name="path"/> is untouched and the temporary file is
    /// removed. Only when the folder takes no new files at all (only
    /// existing ones may be changed) is the file written in place, as
    /// before.
    /// </summary>
    /// <param name="path">The file to write or replace.</param>
    /// <param name="write">Writes the complete new content to the path it is given.</param>
    public static void Replace(string path, Action<string> write)
    {
        var temp = TempPathFor(path);
        try
        {
            write(temp);
        }
        catch (UnauthorizedAccessException) when (!File.Exists(temp))
        {
            write(path);
            return;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        try
        {
            using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Flush(flushToDisk: true);
            }

            CopyPermissions(path, temp);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>
    /// A hidden temporary file next to <paramref name="path"/> with a name
    /// no other write uses.
    /// </summary>
    /// <param name="path">The file being written.</param>
    /// <returns>The temporary file's path.</returns>
    internal static string TempPathFor(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, $".{Path.GetFileName(path)}.scrunch-{Guid.NewGuid():N}.tmp");

    private static void CopyPermissions(string from, string to)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(from))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(to, File.GetUnixFileMode(from));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the new file keeps the default permissions.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup only.
        }
    }
}
