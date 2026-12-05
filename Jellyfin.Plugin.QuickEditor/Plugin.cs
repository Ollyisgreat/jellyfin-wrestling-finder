using System;
using System.Collections.Generic;
using Jellyfin.Plugin.QuickEditor.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.QuickEditor;

/// <summary>
/// Quick Editor: one-page metadata and image editor for shows and movies.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Quick Editor";

    public override Guid Id => Guid.Parse("e9be6bb1-1ede-47e0-bc81-ec585bf4f4bd");

    public override string Description => "Edit show/movie metadata and paste in images from one page.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "QuickEditor",
                DisplayName = "Quick Editor",
                EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "edit"
            }
        };
    }
}
