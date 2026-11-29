using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Jellyfin.Plugin.UrlDownloader.Configuration;

namespace Jellyfin.Plugin.UrlDownloader;

/// <summary>
/// URL Downloader plugin: paste a link, pick a library folder, and yt-dlp fetches the video into it.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "URL Downloader";

    public override Guid Id => Guid.Parse("8f3c2a71-5b4e-4d1a-9c6e-2f7a1b9d3e55");

    public override string Description => "Download a video from a link straight into one of your media library folders using yt-dlp.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "URL Downloader",
                EnableInMainMenu = true,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace)
            }
        };
    }
}
