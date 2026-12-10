using Jellyfin.Plugin.TvShowFinder.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TvShowFinder;

/// <summary>
/// Registers the plugin's services.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<YtDlpLocator>();
        serviceCollection.AddSingleton<FfmpegLocator>();
        serviceCollection.AddSingleton<JsRuntimeLocator>();
        serviceCollection.AddSingleton<ShowGuide>();
        serviceCollection.AddSingleton<ArchiveIndex>();
        serviceCollection.AddSingleton<EpisodeSearchService>();
        serviceCollection.AddSingleton<LibraryLookup>();
        serviceCollection.AddSingleton<BatchSearchManager>();
        serviceCollection.AddSingleton<DownloadManager>();
    }
}
