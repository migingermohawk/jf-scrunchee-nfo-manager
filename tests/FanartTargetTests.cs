using System;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Model.Drawing;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// Each artwork mapping has its own fanart target (default 300 KB): tall
/// pictures use the poster target, all others the fanart target. Settings
/// saved by older versions are converted.
/// </summary>
public sealed class FanartTargetTests : IDisposable
{
    private readonly string _dir;

    public FanartTargetTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nfo-fanart-" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData(2000, 3000, true)]
    [InlineData(3840, 2160, false)]
    [InlineData(1000, 1000, false)]
    [InlineData(1000, 185, false)]
    public void Only_tall_pictures_count_as_posters(int width, int height, bool portrait)
    {
        Assert.Equal(portrait, ImageResizeService.IsPortrait(new ImageDimensions(width, height)));
    }

    [Fact]
    public void A_poster_uses_the_poster_target_and_fanart_the_fanart_target()
    {
        // Both 250 KB; poster target 100 KB, fanart target 300 KB.
        var poster = File250Kb("poster.jpg");
        var fanart = File250Kb("fanart.jpg");

        var posterResult = ImageResizeService.TryResizeToTarget(Encoder(new ImageDimensions(2000, 3000)), poster, 100 * 1024, 300 * 1024);
        var fanartResult = ImageResizeService.TryResizeToTarget(Encoder(new ImageDimensions(3840, 2160)), fanart, 100 * 1024, 300 * 1024);

        Assert.True(posterResult.Resized, posterResult.Reason);
        Assert.False(fanartResult.Resized);
        Assert.Contains("300KB target", fanartResult.Reason, StringComparison.Ordinal);
        Assert.Equal(250 * 1024, new FileInfo(fanart).Length);
    }

    [Fact]
    public void Mappings_saved_before_the_fanart_target_get_300_KB()
    {
        const string oldSettings = """
            <PluginConfiguration>
              <ImageResizeMappings>
                <FolderImageResizeMapping><Id>a</Id><FolderPath>/media/Movies</FolderPath><TargetSizeKb>150</TargetSizeKb></FolderImageResizeMapping>
              </ImageResizeMappings>
            </PluginConfiguration>
            """;
        var settings = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(new StringReader(oldSettings))!;

        var mapping = Assert.Single(settings.ImageResizeMappings);
        Assert.Equal(150, mapping.TargetSizeKb);
        Assert.Equal(300, mapping.FanartTargetSizeKb);
    }

    [Fact]
    public void An_old_scheduled_tag_action_becomes_action_plus_schedule()
    {
        var settings = new PluginConfiguration();
        settings.Mappings.Add(new FolderTagMapping { Id = "a", ScheduledAction = "Remove" });
        settings.Mappings.Add(new FolderTagMapping { Id = "b", ScheduledAction = "None" });

        Assert.True(Plugin.ConvertOldSettings(settings));
        Assert.False(Plugin.ConvertOldSettings(settings));

        var converted = settings.Mappings.Single(m => m.Id == "a");
        Assert.Equal("Remove", converted.Action);
        Assert.True(converted.ScheduledRun);
        Assert.Equal("None", converted.ScheduledAction);
        var untouched = settings.Mappings.Single(m => m.Id == "b");
        Assert.Equal("Add", untouched.Action);
        Assert.False(untouched.ScheduledRun);
    }

    private string File250Kb(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[250 * 1024]);
        return path;
    }

    private static IImageEncoder Encoder(ImageDimensions dimensions)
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
            .Returns((string _, DateTime _, string output, bool _, ImageOrientation? _, int _, ImageProcessingOptions _, ImageFormat _) =>
            {
                File.WriteAllBytes(output, new byte[50 * 1024]);
                return output;
            });
        return mock.Object;
    }
}
