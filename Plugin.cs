using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

[assembly: Guid("a420b514-4b20-4c11-bf81-9877d03f50de")]

namespace Jellyfin.Plugin.ScrunchNfoManager;

/// <summary>
/// A manual, admin-driven tool that maps a library folder path to a tag -
/// running it applies that tag to every media item under that folder
/// (recursively), skipping items that already have it, and can also strip
/// the tag back off the same way. No automation/scheduling beyond a
/// manually-triggered "Run" - see <see cref="ScheduledTasks.ApplyMappingsTask"/>.
///
/// Formerly "Scrunchee Tagger": tagging is one feature of a broader job - keeping each item's NFO
/// file (and Jellyfin's own DB) correct and durable, since Jellyfin's own
/// NFO saver often doesn't actually run (see <see cref="Services.NfoService"/>'s
/// own doc comment for why). The plugin <see cref="Id"/> is deliberately
/// unchanged across the rename, so an existing install's saved
/// <see cref="PluginConfiguration.Mappings"/> survive the upgrade.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        Memory = new RunMemory(Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.ScrunchNfoManager.memory.json"));
        if (ConvertOldSettings(Configuration))
        {
            SaveConfiguration();
        }
    }

    /// <summary>
    /// Gets the current plugin instance, so <see cref="Api.AdminController"/> and
    /// <see cref="ScheduledTasks.ApplyMappingsTask"/> can reach
    /// <see cref="BasePlugin{TConfigurationType}.Configuration"/> without their own DI registration.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Gets or sets the tag <see cref="ScheduledTasks.PurgeTagTask"/> should
    /// remove everywhere the next time it runs. Deliberately not part of
    /// <see cref="PluginConfiguration"/> - it's a one-shot instruction for
    /// the very next run, not a durable setting, and Jellyfin's scheduled
    /// task interface has no way to take a parameter directly, so this is how
    /// <see cref="Api.AdminController.PurgeTag"/> hands it off before
    /// queuing the task. Cleared by the task itself once it's read it.
    /// </summary>
    public string? PendingPurgeTagName { get; set; }

    /// <summary>
    /// Gets the mappings "Run now" asked to run, one queue per task. A task
    /// that finds ids waiting runs only those mappings, once.
    /// </summary>
    public RunNowQueue RunNow { get; } = new();

    /// <summary>
    /// Gets what the last runs did for each title, so scheduled runs can
    /// skip the unchanged ones (NFO-16).
    /// </summary>
    public RunMemory Memory { get; }

    /// <summary>
    /// Converts settings saved by older versions: a tag mapping's
    /// <see cref="FolderTagMapping.ScheduledAction"/> (Add or Remove on
    /// schedule) becomes <see cref="FolderTagMapping.Action"/> plus
    /// <see cref="FolderTagMapping.ScheduledRun"/>.
    /// </summary>
    /// <param name="configuration">The loaded settings.</param>
    /// <returns><see langword="true"/> when anything was converted and needs saving.</returns>
    internal static bool ConvertOldSettings(PluginConfiguration configuration)
    {
        var changed = false;
        foreach (var mapping in configuration.Mappings)
        {
            if (mapping.ScheduledAction is "Add" or "Remove")
            {
                mapping.Action = mapping.ScheduledAction;
                mapping.ScheduledRun = true;
                mapping.ScheduledAction = "None";
                changed = true;
            }
        }

        return changed;
    }

    /// <inheritdoc />
    public override string Name => "Scrunchee NFO Manager";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("a420b514-4b20-4c11-bf81-9877d03f50de");

    /// <inheritdoc />
    public override string Description =>
        "Tags titles by folder, keeps their NFO files in step, fills in missing details and artwork from TMDB, "
        + "and shrinks oversized pictures.";

    /// <inheritdoc />
    /// <remarks>
    /// Two separate pages, not one - Jellyfin's DashboardController serves
    /// exactly one embedded resource per registered page Name via
    /// GET /web/ConfigurationPage?name=&lt;Name&gt;, with no mechanism that
    /// auto-resolves a companion .js file from the HTML's data-controller
    /// attribute (confirmed against jf-scrunchee-plugin's own Plugin.cs,
    /// which hit this exact bug in its 1.0.0.0/1.0.1.0 releases). Registering
    /// only the HTML page leaves the script permanently unservable.
    /// </remarks>
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "ScrunchNfoManager",
            DisplayName = "NFO Manager",
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.nfomanager.html",
            // Listed in the dashboard's side menu, not only under
            // Dashboard > Plugins. MenuSection is not set: jellyfin-web
            // (PluginDrawerSection.tsx) never reads it and always shows
            // plugin pages under one "Plugins" heading.
            EnableInMainMenu = true,
            MenuIcon = "description",
        };
        yield return new PluginPageInfo
        {
            Name = "scrunchnfomanagerjs",
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.nfomanager.js",
        };
    }
}
