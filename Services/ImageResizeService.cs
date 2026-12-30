using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Model.Drawing;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Shrinks a single poster/fanart/backdrop image file toward a target file
/// size, in place - smaller artwork makes the server's API and clients
/// faster. Uses
/// Jellyfin's own <see cref="IImageEncoder"/> (the same Skia-backed encoder
/// the server already uses for image transcoding/thumbnails), so this needs
/// no bundled native image library of its own - it's resolved from the host
/// process via DI, same as any other Jellyfin-provided service here.
/// </summary>
public static class ImageResizeService
{
    /// <summary>
    /// File extensions this service will consider resizing - deliberately
    /// broad (every image in the folder) rather than
    /// matching specific Kodi/Jellyfin filename conventions
    /// (poster.jpg/fanart.jpg/season01-poster.jpg/...), since a mixed-folder
    /// movie's artwork is named after the video file, not a fixed name.
    /// </summary>
    public static readonly string[] SupportedExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    /// <summary>
    /// JPEG/WebP quality values tried in order, highest (best quality)
    /// first - the first one that lands the re-encoded file at or under the
    /// target size wins, so quality is only ever traded away as far as
    /// actually needed for this specific image.
    /// </summary>
    private static readonly int[] QualityLadder = [90, 80, 70, 60, 50, 40, 30];

    /// <summary>
    /// PNG is lossless and ignores the quality setting: one attempt per width.
    /// </summary>
    private static readonly int[] PngQuality = [90];

    /// <summary>
    /// Width multipliers tried, outermost loop, only once the full quality
    /// ladder at the current width still can't hit the target - e.g. a very
    /// large source backdrop where even the lowest quality setting alone
    /// isn't enough. 1.0 (no downscale) is always tried first, and no width
    /// below <see cref="MinWidthFor"/> is ever tried.
    /// </summary>
    private static readonly double[] WidthMultipliers = [1.0, 0.85, 0.7, 0.55, 0.4];

    /// <summary>
    /// At most two pictures are re-encoded at once across the plugin (the
    /// tasks, new items and One title), the same limit Scrunchee Sync's
    /// shrinker uses: encoding is heavy on the processor and memory.
    /// Taken only for the encoding itself, so pictures already under their
    /// target never wait.
    /// </summary>
    internal static readonly SemaphoreSlim EncodeSlots = new(2);

    /// <summary>
    /// The narrowest a portrait picture (a poster) is ever made, in pixels.
    /// </summary>
    internal const int PortraitMinWidth = 1000;

    /// <summary>
    /// The narrowest a landscape picture (fanart, a thumbnail) is ever made,
    /// in pixels: full HD, so backgrounds stay sharp on a TV.
    /// </summary>
    internal const int LandscapeMinWidth = 1920;

    /// <summary>
    /// The narrowest <paramref name="dimensions"/> may be made: 1000 px for
    /// a portrait picture, 1920 px otherwise. A picture already narrower
    /// than that is never made narrower.
    /// </summary>
    /// <param name="dimensions">The picture's current size.</param>
    /// <returns>The width floor, in pixels.</returns>
    internal static int MinWidthFor(ImageDimensions dimensions) =>
        IsPortrait(dimensions) ? PortraitMinWidth : LandscapeMinWidth;

    /// <summary>
    /// Whether a picture is taller than it is wide: a poster. Everything
    /// else (fanart, backgrounds, episode thumbnails, banners, square art)
    /// counts as fanart for the size target and the width floor.
    /// </summary>
    /// <param name="dimensions">The picture's size.</param>
    /// <returns><see langword="true"/> for a portrait picture.</returns>
    internal static bool IsPortrait(ImageDimensions dimensions) => dimensions.Height > dimensions.Width;

    /// <summary>
    /// The widths a resize tries, in order: full size (<see langword="null"/>)
    /// first, then each step of <see cref="WidthMultipliers"/> that stays at
    /// or above <see cref="MinWidthFor"/>.
    /// </summary>
    /// <param name="dimensions">The picture's current size.</param>
    /// <returns>The maximum widths to try; <see langword="null"/> means no downscale.</returns>
    internal static List<int?> WidthsToTry(ImageDimensions dimensions)
    {
        var floor = MinWidthFor(dimensions);
        var widths = new List<int?> { null };
        foreach (var multiplier in WidthMultipliers)
        {
            if (multiplier >= 1.0)
            {
                continue;
            }

            var width = (int)(dimensions.Width * multiplier);
            if (width < floor)
            {
                break;
            }

            widths.Add(width);
        }

        return widths;
    }

    /// <summary>
    /// Re-encodes <paramref name="path"/> in place, trying progressively
    /// lower quality (and, if that alone isn't enough, progressively smaller
    /// dimensions, never below <see cref="MinWidthFor"/>) until the result
    /// is at or under <paramref name="targetBytes"/>. When no attempt gets
    /// there, the file is left exactly as it was: writing the smallest
    /// attempt instead made busy fanart blurry and blocky, and every later
    /// run shrank it again. PNG ignores the quality setting, so a PNG gets
    /// one attempt per width. Already-small files and unsupported
    /// extensions are left untouched too.
    ///
    /// Attempts go to a temporary file with a unique name in the same
    /// folder, so two runs on the same folder at once never touch each
    /// other's files; the original is only replaced by a finished attempt.
    /// </summary>
    /// <param name="encoder">Instance of the <see cref="IImageEncoder"/> interface.</param>
    /// <param name="path">Absolute path to the image file to resize, in place.</param>
    /// <param name="posterTargetBytes">The target file size, in bytes, for a portrait picture (a poster).</param>
    /// <param name="fanartTargetBytes">The target file size, in bytes, for any other picture (fanart and other wide pictures; see <see cref="IsPortrait"/>).</param>
    /// <param name="logger">Optional - failures are logged at Warning, skips at Debug.</param>
    /// <returns>Whether the file was actually rewritten, a human-readable reason, and how many bytes were saved (0 if not resized).</returns>
    public static (bool Resized, string Reason, long BytesSaved) TryResizeToTarget(
        IImageEncoder encoder,
        string path,
        long posterTargetBytes,
        long fanartTargetBytes,
        ILogger? logger = null)
    {
        // One picture that can't be handled (a corrupt file, an encoder
        // error of a kind not expected below) must not stop a whole run,
        // the same as in Scrunchee Sync's shrinker. The original is only
        // ever replaced by a finished attempt, so it is left as it was.
        try
        {
            return Resize(encoder, path, posterTargetBytes, fanartTargetBytes, logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not shrink {Path}; left as it is.", path);
            return (false, $"Could not shrink it ({ex.Message}) - left as it is.", 0);
        }
    }

    private static (bool Resized, string Reason, long BytesSaved) Resize(
        IImageEncoder encoder,
        string path,
        long posterTargetBytes,
        long fanartTargetBytes,
        ILogger? logger)
    {
        var extension = Path.GetExtension(path);
        var format = ExtensionToFormat(extension);
        if (format is null)
        {
            return (false, $"Unsupported image type \"{extension}\" - skipped.", 0);
        }

        FileInfo originalInfo;
        try
        {
            originalInfo = new FileInfo(path);
            if (!originalInfo.Exists)
            {
                return (false, "File no longer exists.", 0);
            }
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "Could not stat {Path} for resizing.", path);
            return (false, "Could not read the file.", 0);
        }

        // Small enough for either target: no need to read the picture at all.
        var originalSize = originalInfo.Length;
        if (originalSize <= Math.Min(posterTargetBytes, fanartTargetBytes))
        {
            return (false, $"Already {FormatBytes(originalSize)}, at or under the target.", 0);
        }

        ImageDimensions originalDimensions;
        try
        {
            originalDimensions = encoder.GetImageSize(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            logger?.LogWarning(ex, "Could not read dimensions for {Path} - skipping resize.", path);
            return (false, "Could not read the image's dimensions.", 0);
        }

        var targetBytes = IsPortrait(originalDimensions) ? posterTargetBytes : fanartTargetBytes;
        if (originalSize <= targetBytes)
        {
            return (false, $"Already {FormatBytes(originalSize)}, at or under the {FormatBytes(targetBytes)} target.", 0);
        }

        var tempPath = TempPathFor(path);
        var qualities = format == ImageFormat.Png ? PngQuality : QualityLadder;
        var floor = MinWidthFor(originalDimensions);

        EncodeSlots.Wait();
        try
        {
            foreach (var maxWidth in WidthsToTry(originalDimensions))
            {
                foreach (var quality in qualities)
                {
                    TryDelete(tempPath);

                    var options = new ImageProcessingOptions
                    {
                        Quality = quality,
                        MaxWidth = maxWidth,
                        // Leaving this null (its own default) crashes SkiaEncoder.EncodeImage
                        // with "Value cannot be null. (Parameter 'source')"
                        // inside ImageProcessingOptions.HasDefaultOptions,
                        // which enumerates this collection unconditionally.
                        // The one format actually being requested is the
                        // only sensible value here.
                        SupportedOutputFormats = [format.Value],
                    };

                    try
                    {
                        encoder.EncodeImage(path, originalInfo.LastWriteTimeUtc, tempPath, true, null, quality, options, format.Value);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
                    {
                        logger?.LogWarning(ex, "Encoding {Path} at quality {Quality}/width {Width} failed.", path, quality, maxWidth);
                        continue;
                    }

                    var attemptInfo = new FileInfo(tempPath);
                    if (!attemptInfo.Exists || attemptInfo.Length > targetBytes)
                    {
                        continue;
                    }

                    var newSize = attemptInfo.Length;
                    File.Move(tempPath, path, true);
                    var width = maxWidth ?? originalDimensions.Width;
                    logger?.LogInformation(
                        "Resized {Path}: {Original} -> {New} (quality {Quality}, width {Width}).",
                        path,
                        FormatBytes(originalSize),
                        FormatBytes(newSize),
                        quality,
                        width);
                    var qualityNote = format == ImageFormat.Png ? string.Empty : $"quality {quality}, ";
                    return (true, $"Resized from {FormatBytes(originalSize)} to {FormatBytes(newSize)} ({qualityNote}{width} px wide).", originalSize - newSize);
                }
            }

            logger?.LogInformation(
                "Could not get {Path} ({Original}) under {Target} without going below {Floor} px wide; left as it is.",
                path,
                FormatBytes(originalSize),
                FormatBytes(targetBytes),
                floor);
            return (false, $"Could not get it under {FormatBytes(targetBytes)} without making it narrower than {floor} px - left as it is.", 0);
        }
        finally
        {
            EncodeSlots.Release();
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// A temporary file next to <paramref name="path"/> with a name no other
    /// run uses: hidden (leading dot), unique, and keeping the extension so
    /// the encoder writes the same format.
    /// </summary>
    /// <param name="path">The image being resized.</param>
    /// <returns>The temporary file's path, in the same folder.</returns>
    internal static string TempPathFor(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileName(path);
        return Path.Combine(directory, $".{name}.scrunch-{Guid.NewGuid():N}{Path.GetExtension(path)}");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup only.
        }
    }

    private static ImageFormat? ExtensionToFormat(string extension) => extension.ToUpperInvariant() switch
    {
        ".JPG" or ".JPEG" => ImageFormat.Jpg,
        ".PNG" => ImageFormat.Png,
        ".WEBP" => ImageFormat.Webp,
        _ => null,
    };

    internal static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024.0 * 1024.0):0.##}MB"
        : $"{bytes / 1024.0:0.#}KB";
}
