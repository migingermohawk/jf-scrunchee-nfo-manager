using System;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// Tests that need <see cref="Plugin.Instance"/> (a static) share this
/// collection, so they never run at the same time.
/// </summary>
[CollectionDefinition(Collection)]
public sealed class PluginInstance
{
    public const string Collection = "Plugin instance";

    /// <summary>
    /// Starts a plugin with fresh settings, stored nowhere.
    /// </summary>
    /// <param name="folder">A folder for the plugin's paths.</param>
    /// <param name="settings">Settings to start from; fresh ones when null.</param>
    /// <returns>The plugin's settings.</returns>
    public static PluginConfiguration Start(string folder, PluginConfiguration? settings = null)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(folder);
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(folder);
        var serializer = new Mock<IXmlSerializer>();
        serializer.Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>())).Returns(settings ?? new PluginConfiguration());
        return new Plugin(paths.Object, serializer.Object).Configuration;
    }
}
