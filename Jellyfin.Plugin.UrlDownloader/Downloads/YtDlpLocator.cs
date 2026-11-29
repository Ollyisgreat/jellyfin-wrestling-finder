using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UrlDownloader.Downloads;

/// <summary>
/// Finds (or installs) the yt-dlp, Deno and ffmpeg executables.
/// </summary>
public class YtDlpLocator
{
    private const string YtDlpReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string DenoReleaseBase = "https://github.com/denoland/deno/releases/latest/download/";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<YtDlpLocator> _logger;
    private readonly string _toolsDir;
    private readonly SemaphoreSlim _denoLock = new(1, 1);
    private string? _writtenCookies;
    private bool _denoDownloadFailed;

    public YtDlpLocator(
        IApplicationPaths appPaths,
        IHttpClientFactory httpClientFactory,
        IMediaEncoder mediaEncoder,
        ILogger<YtDlpLocator> logger)
    {
        _httpClientFactory = httpClientFactory;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _toolsDir = Path.Combine(appPaths.DataPath, "url-downloader");
    }

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private string BundledYtDlpPath => Path.Combine(_toolsDir, IsWindows ? "yt-dlp.exe" : "yt-dlp");

    private string BundledDenoPath => Path.Combine(_toolsDir, IsWindows ? "deno.exe" : "deno");

    public string ResolveYtDlp()
    {
        var configured = Plugin.Instance?.Configuration.YtDlpPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return File.Exists(BundledYtDlpPath) ? BundledYtDlpPath : "yt-dlp";
    }

    /// <summary>
    /// Returns the configured or an already-installed Deno, without downloading anything.
    /// </summary>
    public string? FindDeno()
    {
        var configured = Plugin.Instance?.Configuration.DenoPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            BundledDenoPath,
            string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".deno", "bin", IsWindows ? "deno.exe" : "deno"),
            "/usr/local/bin/deno",
            "/usr/bin/deno"
        };
        return candidates.FirstOrDefault(c => c is not null && File.Exists(c));
    }

    /// <summary>
    /// Returns a Deno for yt-dlp (needed for YouTube), downloading one into the plugin's folder the first time if none is found.
    /// Returns null if none is available, in which case yt-dlp falls back to whatever it can find itself.
    /// </summary>
    public async Task<string?> GetDenoAsync(CancellationToken cancellationToken)
    {
        var found = FindDeno();
        if (found is not null)
        {
            return found;
        }

        await _denoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(BundledDenoPath))
            {
                return BundledDenoPath;
            }

            if (_denoDownloadFailed)
            {
                return null;
            }

            try
            {
                await InstallDenoAsync(cancellationToken).ConfigureAwait(false);
                return BundledDenoPath;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _logger.LogWarning(ex, "Could not download Deno; YouTube downloads may fail");
                _denoDownloadFailed = true;
                return null;
            }
        }
        finally
        {
            _denoLock.Release();
        }
    }

    public string? ResolveFfmpeg()
    {
        var configured = Plugin.Instance?.Configuration.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        // Jellyfin's own ffmpeg (jellyfin-ffmpeg) works fine for yt-dlp's merging/remuxing.
        var encoder = _mediaEncoder.EncoderPath;
        return string.IsNullOrWhiteSpace(encoder) ? null : encoder;
    }

    /// <summary>
    /// Writes the pasted cookies to a file yt-dlp can read, returning null when none are set.
    /// yt-dlp refreshes the file itself, so it is only rewritten when the pasted text changes.
    /// </summary>
    public string? PrepareCookiesFile()
    {
        var cookies = Plugin.Instance?.Configuration.Cookies;
        if (string.IsNullOrWhiteSpace(cookies))
        {
            return null;
        }

        var path = Path.Combine(_toolsDir, "cookies.txt");
        lock (this)
        {
            if (_writtenCookies != cookies || !File.Exists(path))
            {
                Directory.CreateDirectory(_toolsDir);
                var text = cookies.Replace("\r\n", "\n", StringComparison.Ordinal);
                if (!text.StartsWith("# Netscape HTTP Cookie File", StringComparison.Ordinal)
                    && !text.StartsWith("# HTTP Cookie File", StringComparison.Ordinal))
                {
                    text = "# Netscape HTTP Cookie File\n" + text;
                }

                File.WriteAllText(path, text);
                if (!IsWindows)
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                _writtenCookies = cookies;
            }
        }

        return path;
    }

    /// <summary>
    /// Downloads the latest standalone yt-dlp and Deno (which yt-dlp needs for YouTube) into the Jellyfin data folder.
    /// </summary>
    public async Task<string> InstallLatestAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_toolsDir);

        var ytDlpTmp = BundledYtDlpPath + ".download";
        await DownloadAsync(YtDlpReleaseBase + GetYtDlpAssetName(), ytDlpTmp, cancellationToken).ConfigureAwait(false);
        File.Move(ytDlpTmp, BundledYtDlpPath, overwrite: true);
        MakeExecutable(BundledYtDlpPath);

        await InstallDenoAsync(cancellationToken).ConfigureAwait(false);
        _denoDownloadFailed = false;

        return BundledYtDlpPath;
    }

    private async Task InstallDenoAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_toolsDir);
        var denoZip = Path.Combine(_toolsDir, "deno.zip.download");
        await DownloadAsync(DenoReleaseBase + GetDenoAssetName(), denoZip, cancellationToken).ConfigureAwait(false);
        using (var archive = ZipFile.OpenRead(denoZip))
        {
            var entry = archive.GetEntry(Path.GetFileName(BundledDenoPath))
                ?? throw new IOException("The Deno download did not contain the deno program.");
            entry.ExtractToFile(BundledDenoPath + ".download", overwrite: true);
        }

        File.Delete(denoZip);
        File.Move(BundledDenoPath + ".download", BundledDenoPath, overwrite: true);
        MakeExecutable(BundledDenoPath);
    }

    private static void MakeExecutable(string path)
    {
        if (!IsWindows)
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private async Task DownloadAsync(string url, string destination, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Downloading {Url}", url);
        var client = _httpClientFactory.CreateClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            var dest = File.Create(destination);
            await using (dest.ConfigureAwait(false))
            {
                await source.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string GetYtDlpAssetName()
    {
        var arch = RuntimeInformation.OSArchitecture;
        if (IsWindows)
        {
            return arch == Architecture.X86 ? "yt-dlp_x86.exe" : "yt-dlp.exe";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "yt-dlp_macos";
        }

        return arch switch
        {
            Architecture.Arm64 => "yt-dlp_linux_aarch64",
            Architecture.Arm => "yt-dlp_linux_armv7l",
            _ => "yt-dlp_linux"
        };
    }

    private static string GetDenoAssetName()
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (IsWindows)
        {
            return "deno-x86_64-pc-windows-msvc.zip";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return arm ? "deno-aarch64-apple-darwin.zip" : "deno-x86_64-apple-darwin.zip";
        }

        return arm ? "deno-aarch64-unknown-linux-gnu.zip" : "deno-x86_64-unknown-linux-gnu.zip";
    }
}
