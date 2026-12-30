using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// What the last run did for each title, so a scheduled run can skip the
/// titles that haven't changed (NFO-16): enrichment when the title's NFO is
/// as it was after it was last enriched with the same fields, artwork
/// fetching when the same kinds were fetched and those files are still
/// there. Every title is done again after <see cref="RecheckAfter"/>, so
/// changes on TMDB still arrive. Run now and One title never skip.
/// Kept in a JSON file beside the plugin's settings; losing it only means
/// the titles are done again.
/// </summary>
public sealed class RunMemory
{
    /// <summary>How long a title counts as done.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(30);

    /// <summary>The memory for enrichment.</summary>
    public const string Enrichment = "enrich";

    /// <summary>The memory for artwork fetching.</summary>
    public const string Artwork = "art";

    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, Entry>? _entries;
    private bool _dirty;

    /// <summary>
    /// Initializes a new instance of the <see cref="RunMemory"/> class.
    /// </summary>
    /// <param name="path">The JSON file it is kept in.</param>
    public RunMemory(string path) => _path = path;

    /// <summary>
    /// The key an enrichment run is remembered under: its fields and whether
    /// it replaces what is there.
    /// </summary>
    /// <param name="fields">The fields.</param>
    /// <param name="overwrite">Whether details are replaced.</param>
    /// <returns>The key.</returns>
    public static string EnrichmentSignature(IEnumerable<string> fields, bool overwrite) =>
        string.Join(",", fields.Order(StringComparer.Ordinal)) + (overwrite ? "|replace" : "|fill");

    /// <summary>
    /// The key an artwork fetch is remembered under: the kinds fetched.
    /// </summary>
    /// <param name="fields">The artwork kinds.</param>
    /// <returns>The key.</returns>
    public static string ArtworkSignature(IEnumerable<string> fields) =>
        string.Join(",", fields.Order(StringComparer.Ordinal));

    /// <summary>
    /// Whether <paramref name="itemId"/> was done less than
    /// <see cref="RecheckAfter"/> ago with the same <paramref name="signature"/>,
    /// its NFO is unchanged since (when given) and every file written then
    /// is still there.
    /// </summary>
    /// <param name="kind"><see cref="Enrichment"/> or <see cref="Artwork"/>.</param>
    /// <param name="itemId">The title.</param>
    /// <param name="signature">From <see cref="EnrichmentSignature"/> or <see cref="ArtworkSignature"/>.</param>
    /// <param name="nfoWriteUtc">The NFO's last write time now, or <see langword="null"/> when it isn't compared.</param>
    /// <param name="nowUtc">The time now.</param>
    /// <returns><see langword="true"/> when the title can be skipped.</returns>
    public bool IsDone(string kind, Guid itemId, string signature, DateTime? nfoWriteUtc, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (!Entries().TryGetValue(Key(kind, itemId), out var entry))
            {
                return false;
            }

            return entry.Signature == signature
                && nowUtc - entry.DoneUtc < RecheckAfter
                && entry.NfoWriteUtc == nfoWriteUtc
                && entry.Files.All(File.Exists);
        }
    }

    /// <summary>
    /// Remembers that <paramref name="itemId"/> was just done.
    /// </summary>
    /// <param name="kind"><see cref="Enrichment"/> or <see cref="Artwork"/>.</param>
    /// <param name="itemId">The title.</param>
    /// <param name="signature">From <see cref="EnrichmentSignature"/> or <see cref="ArtworkSignature"/>.</param>
    /// <param name="nfoWriteUtc">The NFO's last write time after the run, or <see langword="null"/>.</param>
    /// <param name="files">The files the run wrote, which must still be there to skip it.</param>
    /// <param name="nowUtc">The time now.</param>
    public void Remember(string kind, Guid itemId, string signature, DateTime? nfoWriteUtc, IEnumerable<string>? files, DateTime nowUtc)
    {
        lock (_lock)
        {
            Entries()[Key(kind, itemId)] = new Entry
            {
                Signature = signature,
                DoneUtc = nowUtc,
                NfoWriteUtc = nfoWriteUtc,
                Files = files?.ToList() ?? new List<string>(),
            };
            _dirty = true;
        }
    }

    /// <summary>
    /// Writes what was remembered to disk, leaving out titles done longer
    /// ago than <see cref="RecheckAfter"/>.
    /// </summary>
    /// <param name="nowUtc">The time now.</param>
    /// <param name="logger">Optional: a failed write is logged and otherwise ignored.</param>
    public void Save(DateTime nowUtc, ILogger? logger = null)
    {
        lock (_lock)
        {
            if (!_dirty || _entries is null)
            {
                return;
            }

            var keep = _entries.Where(e => nowUtc - e.Value.DoneUtc < RecheckAfter).ToDictionary(e => e.Key, e => e.Value);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                SafeFileWriter.Replace(_path, temp => File.WriteAllText(temp, JsonSerializer.Serialize(keep)));
                _entries = keep;
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "Could not save what the last run did to {Path}; the titles will be done again next time.", _path);
            }
        }
    }

    private static string Key(string kind, Guid itemId) => $"{kind}:{itemId:N}";

    private Dictionary<string, Entry> Entries()
    {
        if (_entries is not null)
        {
            return _entries;
        }

        try
        {
            _entries = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable: start again, every title is simply done once more.
            _entries = new();
        }

        return _entries;
    }

    /// <summary>What was remembered for one title.</summary>
    internal sealed class Entry
    {
        /// <summary>Gets or sets the run's fields, from <see cref="EnrichmentSignature"/> or <see cref="ArtworkSignature"/>.</summary>
        public string Signature { get; set; } = string.Empty;

        /// <summary>Gets or sets when the title was done.</summary>
        public DateTime DoneUtc { get; set; }

        /// <summary>Gets or sets the NFO's last write time after the run.</summary>
        public DateTime? NfoWriteUtc { get; set; }

        /// <summary>Gets or sets the files the run wrote.</summary>
        public List<string> Files { get; set; } = new();
    }
}
