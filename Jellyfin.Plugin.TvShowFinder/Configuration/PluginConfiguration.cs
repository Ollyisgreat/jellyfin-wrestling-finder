using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TvShowFinder.Configuration;

/// <summary>
/// Plugin settings.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the library folder used last (for shows not yet in the library).</summary>
    public string DownloadPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the subfolder inside the library folder used last (empty = none).</summary>
    public string LastSubfolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the minimum length, as a percentage of the episode's normal running time.</summary>
    public int MinLengthPercent { get; set; } = 60;

    /// <summary>Gets or sets the number of results to fetch per site.</summary>
    public int ResultsPerSource { get; set; } = 10;

    /// <summary>Gets or sets how many Internet Archive uploads of a show to look inside.</summary>
    public int ArchiveItemsToCheck { get; set; } = 15;

    /// <summary>Gets or sets the maximum video height to download.</summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>Gets or sets a value indicating whether Internet Archive is searched.</summary>
    public bool SearchInternetArchive { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether YouTube is searched.</summary>
    public bool SearchYouTube { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Dailymotion is searched.</summary>
    public bool SearchDailymotion { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether OK.ru is searched.
    /// </summary>
    public bool SearchOkRu { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether season/series searches skip YouTube and Dailymotion for episodes Internet Archive already has (much faster).</summary>
    public bool ArchiveOnlyWhenFound { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a library scan runs after each download.</summary>
    public bool ScanLibraryAfterDownload { get; set; } = true;

    /// <summary>Gets or sets YouTube cookies (Netscape cookies.txt format).</summary>
    public string YouTubeCookies { get; set; } = string.Empty;

    /// <summary>Gets or sets the path to yt-dlp (empty = find or download it).</summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the path to ffmpeg (empty = find or download it).</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether yt-dlp, ffmpeg and Deno may be downloaded automatically.</summary>
    public bool AutoInstallYtDlp { get; set; } = true;
}
