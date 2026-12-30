using Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ScrunchNfoManager;

/// <summary>
/// Registers this plugin's own services into Jellyfin's DI container -
/// found and invoked automatically by Jellyfin at startup (any type in the
/// plugin assembly implementing <see cref="IPluginServiceRegistrator"/>),
/// same mechanism every Jellyfin plugin that needs a background service
/// uses. Only needed for <see cref="ItemAddedWatcherService"/> - every
/// other service in this plugin is either a plain static class or reached
/// via <see cref="Plugin.Instance"/>, neither of which need registering.
/// </summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<ItemAddedWatcherService>();
    }
}
