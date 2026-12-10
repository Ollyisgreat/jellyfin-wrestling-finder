using System;
using System.Collections.Generic;
using Jellyfin.Plugin.TvShowFinder.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TvShowFinder;

/// <summary>
/// TV Show Finder: pick a show, find its episodes on Internet Archive / YouTube / Dailymotion and download them into Jellyfin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <inheritdoc />
    public override string Name => "TV Show Finder";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("341b2641-b005-4aa7-acbf-25fd35bebc7b");

    /// <inheritdoc />
    public override string Description => "Pick a TV show, find its episodes on Internet Archive, YouTube and Dailymotion, and download them into your library: one episode, a season, the whole series or just the ones you're missing.";

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "TvShowFinder",
                DisplayName = "TV Show Finder",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "live_tv"
            }
        };
    }
}
