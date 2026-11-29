using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.UrlDownloader.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the path to yt-dlp. Empty means "use the copy the plugin installed, else yt-dlp on PATH".
    /// </summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path to ffmpeg, used by yt-dlp to merge audio/video. Empty means Jellyfin's bundled ffmpeg or PATH.
    /// </summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path to Deno, the JavaScript runtime yt-dlp needs for YouTube. Empty means the copy the plugin installed, else PATH.
    /// </summary>
    public string DenoPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the yt-dlp format selector.
    /// </summary>
    public string Format { get; set; } = "bv*+ba/b";

    /// <summary>
    /// Gets or sets the yt-dlp output filename template (relative to the chosen folder).
    /// </summary>
    public string OutputTemplate { get; set; } = "%(title)s.%(ext)s";

    /// <summary>
    /// Gets or sets a value indicating whether to remux the result to mp4 so it direct-plays on more clients.
    /// </summary>
    public bool RemuxToMp4 { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to trigger a library scan once a download finishes.
    /// </summary>
    public bool ScanLibraryWhenDone { get; set; } = true;

    /// <summary>
    /// Gets or sets extra raw arguments passed to yt-dlp (one per line), e.g. --cookies /config/cookies.txt.
    /// </summary>
    public string ExtraArguments { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets cookies in Netscape cookies.txt format, used for sites that need a login (e.g. age-restricted YouTube).
    /// </summary>
    public string Cookies { get; set; } = string.Empty;
}
