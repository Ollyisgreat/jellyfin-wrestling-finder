using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.WrestlingFinder.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the library folder events (PPVs) were last saved into.
    /// </summary>
    public string DownloadPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the subfolder (inside the library folder) events were last saved into, e.g. "PPVs".
    /// </summary>
    public string LastEventSubfolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library folder TV episodes were last saved into.
    /// </summary>
    public string EpisodeDownloadPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the subfolder TV episodes were last saved into, e.g. "Raw".
    /// </summary>
    public string LastEpisodeSubfolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the minimum length (minutes) for a result to count as a full TV episode.
    /// </summary>
    public int MinEpisodeMinutes { get; set; } = 40;

    /// <summary>
    /// Gets or sets the path to yt-dlp. Leave empty to use yt-dlp from PATH, or auto-download it.
    /// </summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets YouTube cookies (Netscape cookies.txt format) used to get past YouTube's "not a bot" check.
    /// </summary>
    public string YouTubeCookies { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path to ffmpeg. Leave empty to find Jellyfin's own ffmpeg automatically.
    /// </summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether yt-dlp (and ffmpeg) may be downloaded automatically if it is missing.
    /// </summary>
    public bool AutoInstallYtDlp { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum video height to download (e.g. 1080).
    /// </summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>
    /// Gets or sets the minimum length (minutes) for a result to count as a full event. Shorter videos (highlights, previews) are hidden by default.
    /// </summary>
    public int MinDurationMinutes { get; set; } = 50;

    /// <summary>
    /// Gets or sets the number of results to fetch per source.
    /// </summary>
    public int ResultsPerSource { get; set; } = 10;

    /// <summary>
    /// Gets or sets a value indicating whether the built-in catalogue (from the Wrestling Chronology app) is used.
    /// </summary>
    public bool UseCatalogue { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether month/year searches skip the web for dates the catalogue already has.
    /// </summary>
    public bool CatalogueOnlyWhenFound { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether YouTube is searched.
    /// </summary>
    public bool SearchYouTube { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the Internet Archive is searched.
    /// </summary>
    public bool SearchInternetArchive { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Dailymotion is searched.
    /// </summary>
    public bool SearchDailymotion { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether OK.ru is searched.
    /// </summary>
    public bool SearchOkRu { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a library scan runs after each download.
    /// </summary>
    public bool ScanLibraryAfterDownload { get; set; } = true;
}
