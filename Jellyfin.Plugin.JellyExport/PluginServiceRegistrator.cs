using Jellyfin.Plugin.JellyExport.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.JellyExport;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ExportService>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<ExportService>());
        serviceCollection.AddHostedService<WebInjection>();
    }
}
