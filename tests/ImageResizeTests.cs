using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Model.Drawing;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// NFO-03: a resize never writes an image worse than the target allows (no
/// width below the floor, no smallest-attempt fallback), and PNG gets one
/// attempt per width. NFO-04: attempts use unique temporary files.
/// </summary>
public sealed class ImageResizeTests : IDisposable
{
    private const int OriginalBytes = 500 * 1024;

    private readonly string _dir;
    private readonly ConcurrentBag<(int? Width, int Quality, string Output)> _attempts = new();

    public ImageResizeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nfo-resize-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public void Widths_never_go_below_the_floor()
    {
        // Landscape (fanart): 1920 px floor.
        Assert.Equal(new int?[] { null, 3264, 2688, 2112 }, ImageResizeService.WidthsToTry(new ImageDimensions(3840, 2160)));
        // Portrait (poster): 1000 px floor.
        Assert.Equal(new int?[] { null, 1700, 1400, 1100 }, ImageResizeService.WidthsToTry(new ImageDimensions(2000, 3000)));
        // Already narrower than the floor: never made narrower.
        Assert.Equal(new int?[] { null }, ImageResizeService.WidthsToTry(new ImageDimensions(1280, 720)));
        Assert.Equal(new int?[] { null }, ImageResizeService.WidthsToTry(new ImageDimensions(680, 1000)));
    }

    [Fact]
    public void Reaches_the_target_at_the_best_quality_that_fits()
    {
        var file = Original("poster.jpg");
        // Full width: quality 70 is the first to fit 300 KB.
        var encoder = Encoder(new ImageDimensions(2000, 3000), (w, q) => q * 4 * 1024);

        var (resized, reason, saved) = ImageResizeService.TryResizeToTarget(encoder, file, 300 * 1024, 300 * 1024);

        Assert.True(resized, reason);
        Assert.Equal(280 * 1024, new FileInfo(file).Length);
        Assert.Equal(OriginalBytes - (280 * 1024), saved);
        Assert.Contains("quality 70", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Leaves_the_file_alone_when_the_target_cannot_be_reached()
    {
        var file = Original("fanart.jpg");
        var before = File.ReadAllBytes(file);
        // Busy 4K fanart: even 1920 px at quality 30 is ~150 KB.
        var encoder = Encoder(new ImageDimensions(3840, 2160), (w, q) => (w ?? 3840) * q * 2);

        var (resized, reason, saved) = ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);

        Assert.False(resized);
        Assert.Equal(0, saved);
        Assert.Contains("left as it is", reason, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.DoesNotContain(_attempts, a => a.Width is < ImageResizeService.LandscapeMinWidth);

        // A later run does not chip away at it either.
        ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(new[] { Path.GetFileName(file) }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void A_poster_is_never_made_narrower_than_1000_px()
    {
        var file = Original("poster.jpg");
        // Only 40% width would fit: not allowed for a poster that ends up 800 px wide.
        var encoder = Encoder(new ImageDimensions(2000, 3000), (w, q) => w is null or > 900 ? OriginalBytes - 1 : 50 * 1024);

        var (resized, _, _) = ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);

        Assert.False(resized);
        Assert.Equal(OriginalBytes, new FileInfo(file).Length);
        Assert.DoesNotContain(_attempts, a => a.Width is < ImageResizeService.PortraitMinWidth);
    }

    [Fact]
    public void A_png_gets_one_attempt_per_width()
    {
        var file = Original("clearlogo.png");
        var dimensions = new ImageDimensions(2000, 3000);
        var encoder = Encoder(dimensions, (w, q) => OriginalBytes - 1);

        ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);

        Assert.Equal(ImageResizeService.WidthsToTry(dimensions).Count, _attempts.Count);
        Assert.Single(_attempts.Select(a => a.Quality).Distinct());
    }

    [Fact]
    public void Attempts_go_to_unique_hidden_temporary_files_in_the_same_folder()
    {
        var file = Original("fanart.jpg");
        var encoder = Encoder(new ImageDimensions(3840, 2160), (w, q) => OriginalBytes - 1);

        ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);
        ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024);

        var outputs = _attempts.Select(a => a.Output).Distinct().ToList();
        Assert.Equal(2, outputs.Count);
        Assert.All(outputs, o =>
        {
            Assert.Equal(_dir, Path.GetDirectoryName(o));
            Assert.StartsWith(".fanart.jpg.scrunch-", Path.GetFileName(o), StringComparison.Ordinal);
            Assert.EndsWith(".jpg", o, StringComparison.Ordinal);
        });
        // Nothing left behind.
        Assert.Equal(new[] { "fanart.jpg" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Two_resizes_of_the_same_file_at_once_do_not_break_it()
    {
        var file = Original("season01-poster.jpg");
        var encoder = Encoder(new ImageDimensions(2000, 3000), (w, q) => q * 1024, delayMs: 30);

        var results = await Task.WhenAll(
            Task.Run(() => ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024)),
            Task.Run(() => ImageResizeService.TryResizeToTarget(encoder, file, 100 * 1024, 100 * 1024)));

        // Whichever finishes first resizes it; the other either does the
        // same or finds it already small. Neither breaks the file.
        Assert.Contains(results, r => r.Resized);
        Assert.Equal(90 * 1024, new FileInfo(file).Length);
        Assert.Equal(new[] { "season01-poster.jpg" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void An_unexpected_encoder_error_leaves_the_picture_alone()
    {
        // NFO-18: like Scrunchee Sync's shrinker, one bad picture never stops a run.
        var file = Original("poster.jpg");
        var mock = new Mock<IImageEncoder>();
        mock.Setup(m => m.GetImageSize(It.IsAny<string>())).Returns(new ImageDimensions(2000, 3000));
        mock.Setup(m => m.EncodeImage(
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<ImageOrientation?>(),
                It.IsAny<int>(),
                It.IsAny<ImageProcessingOptions>(),
                It.IsAny<ImageFormat>()))
            .Throws(new ArgumentException("The image data is corrupt."));

        var result = ImageResizeService.TryResizeToTarget(mock.Object, file, 100 * 1024, 100 * 1024);

        Assert.False(result.Resized);
        Assert.Contains("Could not shrink it", result.Reason, StringComparison.Ordinal);
        Assert.Equal(OriginalBytes, new FileInfo(file).Length);
        Assert.Equal(new[] { "poster.jpg" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task At_most_two_pictures_are_encoded_at_once()
    {
        // NFO-18: the same two-at-a-time limit as Scrunchee Sync's shrinker.
        var running = 0;
        var most = 0;
        var mock = new Mock<IImageEncoder>();
        mock.Setup(m => m.GetImageSize(It.IsAny<string>())).Returns(new ImageDimensions(2000, 3000));
        mock.Setup(m => m.EncodeImage(
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<ImageOrientation?>(),
                It.IsAny<int>(),
                It.IsAny<ImageProcessingOptions>(),
                It.IsAny<ImageFormat>()))
            .Returns((string _, DateTime _, string output, bool _, ImageOrientation? _, int _, ImageProcessingOptions _, ImageFormat _) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref most, now);
                Thread.Sleep(100);
                File.WriteAllBytes(output, new byte[10 * 1024]);
                Interlocked.Decrement(ref running);
                return output;
            });
        var files = Enumerable.Range(1, 4).Select(n => Original($"poster{n}.jpg")).ToList();

        var results = await Task.WhenAll(files.Select(f => Task.Run(() => ImageResizeService.TryResizeToTarget(mock.Object, f, 100 * 1024, 100 * 1024))));

        Assert.All(results, r => Assert.True(r.Resized, r.Reason));
        Assert.InRange(most, 1, 2);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private string Original(string name)
    {
        var path = Path.Combine(_dir, name);
        var bytes = new byte[OriginalBytes];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>
    /// An encoder that writes a file whose size depends only on the width
    /// and quality asked for, and records each attempt.
    /// </summary>
    private IImageEncoder Encoder(ImageDimensions dimensions, Func<int?, int, int> sizeFor, int delayMs = 0)
    {
        var mock = new Mock<IImageEncoder>();
        mock.Setup(m => m.GetImageSize(It.IsAny<string>())).Returns(dimensions);
        mock.Setup(m => m.EncodeImage(
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<ImageOrientation?>(),
                It.IsAny<int>(),
                It.IsAny<ImageProcessingOptions>(),
                It.IsAny<ImageFormat>()))
            .Returns((string _, DateTime _, string output, bool _, ImageOrientation? _, int quality, ImageProcessingOptions options, ImageFormat _) =>
            {
                _attempts.Add((options.MaxWidth, quality, output));
                if (delayMs > 0)
                {
                    Thread.Sleep(delayMs);
                }

                File.WriteAllBytes(output, new byte[sizeFor(options.MaxWidth, quality)]);
                return output;
            });
        return mock.Object;
    }
}
