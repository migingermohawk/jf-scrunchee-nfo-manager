using System.IO;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

public class LibraryPathsTests
{
    private static readonly string[] Locations = { "/media/Movies", "/media/TV" };

    [Theory]
    [InlineData("/media/Movies", "/media/Movies", true)]
    [InlineData("/media/Movies/Film (2020)", "/media/Movies", true)]
    [InlineData("/media/Movies/", "/media/Movies", true)]
    [InlineData("/media/Movies2", "/media/Movies", false)]
    [InlineData("/media", "/media/Movies", false)]
    [InlineData("/MEDIA/movies/x", "/media/Movies", true)]
    public void IsUnder_compares_whole_segments(string path, string folder, bool expected)
    {
        Assert.Equal(expected, LibraryPaths.IsUnder(path, folder));
    }

    [Theory]
    [InlineData("/media/Movies/Film (2020)", true)]
    [InlineData("/media/TV", true)]
    [InlineData("/media/Movies/../../etc", false)]
    [InlineData("/media/Movies/../TV/Show", true)]
    [InlineData("/etc/passwd", false)]
    [InlineData("/media/Downloads", false)]
    [InlineData("/media", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_paths_inside_a_library_resolve(string? path, bool expected)
    {
        Assert.Equal(expected, LibraryPaths.TryResolveInsideLibrary(path, Locations, out var full));
        if (expected)
        {
            Assert.Equal(Path.GetFullPath(path!), full);
        }
    }

    [Theory]
    [InlineData("/media", true)]
    [InlineData("/", true)]
    [InlineData("/media/Movies", true)]
    [InlineData("/media/Downloads", false)]
    [InlineData("/srv", false)]
    public void Folders_above_a_library_are_found(string path, bool expected)
    {
        Assert.Equal(expected, LibraryPaths.IsAboveLibrary(path, Locations));
    }

    [Fact]
    public void No_common_root_for_unrelated_drives()
    {
        Assert.Null(LibraryPaths.FindCommonRoot(new[] { "/mnt/a/x", "/srv/b/y" }));
    }
}
