using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    private const string FfmpegReleaseBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<YtDlpLocator> _logger;
    private readonly string _toolsDir;
    private readonly SemaphoreSlim _denoLock = new(1, 1);
    private readonly SemaphoreSlim _ffmpegLock = new(1, 1);
    private string? _ffmpeg;
    private bool _ffmpegDownloadFailed;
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

    /// <summary>
    /// Gets the ffmpeg found by the last <see cref="GetFfmpegAsync"/>, or the configured one, without searching.
    /// </summary>
    public string? KnownFfmpeg
    {
        get
        {
            var configured = Plugin.Instance?.Configuration.FfmpegPath;
            return string.IsNullOrWhiteSpace(configured) ? _ffmpeg : configured.Trim();
        }
    }

    /// <summary>
    /// Returns an ffmpeg that actually runs (yt-dlp needs it to join video and audio), downloading
    /// yt-dlp's own ffmpeg build into the plugin's folder if none is found. Returns null if none is available.
    /// </summary>
    public async Task<string?> GetFfmpegAsync(CancellationToken cancellationToken)
    {
        var configured = Plugin.Instance?.Configuration.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        if (_ffmpeg is not null && File.Exists(_ffmpeg))
        {
            return _ffmpeg;
        }

        await _ffmpegLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var candidate in FfmpegCandidates())
            {
                if (await RunsAsync(candidate, "-version", cancellationToken).ConfigureAwait(false))
                {
                    _logger.LogInformation("Using ffmpeg at {Path}", candidate);
                    return _ffmpeg = candidate;
                }
            }

            if (_ffmpegDownloadFailed)
            {
                return null;
            }

            try
            {
                var downloaded = await InstallFfmpegAsync(cancellationToken).ConfigureAwait(false);
                if (await RunsAsync(downloaded, "-version", cancellationToken).ConfigureAwait(false))
                {
                    return _ffmpeg = downloaded;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                _logger.LogWarning(ex, "Could not download ffmpeg");
            }

            _ffmpegDownloadFailed = true;
            return null;
        }
        finally
        {
            _ffmpegLock.Release();
        }
    }

    private IEnumerable<string> FfmpegCandidates()
    {
        var exe = IsWindows ? "ffmpeg.exe" : "ffmpeg";
        string? encoder = null;
        try
        {
            encoder = _mediaEncoder.EncoderPath;
        }
        catch (InvalidOperationException)
        {
            // Jellyfin hasn't located its encoder yet.
        }

        if (!string.IsNullOrWhiteSpace(encoder))
        {
            yield return encoder;
        }

        yield return Path.Combine(_toolsDir, "ffmpeg", exe);   // our own download
        yield return Path.Combine(AppContext.BaseDirectory, exe); // next to Jellyfin (Windows, some seedboxes)
        yield return "/usr/lib/jellyfin-ffmpeg/ffmpeg";        // Debian/Ubuntu, official Docker image
        yield return "/usr/share/jellyfin-ffmpeg/ffmpeg";
        yield return "/usr/lib/jellyfin-ffmpeg/bin/ffmpeg";
        yield return "/opt/jellyfin-ffmpeg/ffmpeg";
        yield return "/usr/local/bin/ffmpeg";
        yield return "/usr/bin/ffmpeg";
        yield return "/opt/homebrew/bin/ffmpeg";
        yield return "/Applications/Jellyfin.app/Contents/MacOS/ffmpeg";

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            yield return Path.Combine(home, "bin", exe);
            yield return Path.Combine(home, ".local", "bin", exe);
        }

        yield return exe; // on PATH
    }

    /// <summary>
    /// Downloads yt-dlp's static ffmpeg build (includes ffprobe) into the plugin's folder.
    /// </summary>
    private async Task<string> InstallFfmpegAsync(CancellationToken cancellationToken)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        string asset;
        if (IsWindows)
        {
            asset = arm ? "ffmpeg-master-latest-winarm64-gpl.zip" : "ffmpeg-master-latest-win64-gpl.zip";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            asset = arm ? "ffmpeg-master-latest-linuxarm64-gpl.tar.xz" : "ffmpeg-master-latest-linux64-gpl.tar.xz";
        }
        else
        {
            throw new IOException("No prebuilt ffmpeg download for this system; set the ffmpeg path in Settings.");
        }

        var target = Path.Combine(_toolsDir, "ffmpeg");
        var tmp = target + ".tmp";
        if (Directory.Exists(tmp))
        {
            Directory.Delete(tmp, true);
        }

        var extracted = Path.Combine(tmp, "x");
        Directory.CreateDirectory(extracted);
        var archive = Path.Combine(tmp, asset);
        await DownloadAsync(FfmpegReleaseBase + asset, archive, cancellationToken).ConfigureAwait(false);

        if (asset.EndsWith(".zip", StringComparison.Ordinal))
        {
            ZipFile.ExtractToDirectory(archive, extracted);
        }
        else if (!await RunsAsync("tar", new[] { "-xJf", archive, "-C", extracted }, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Could not extract the ffmpeg download (is 'tar' with xz support installed?).");
        }

        // The archive holds <name>/bin/ffmpeg and ffprobe; keep just that bin folder.
        var exe = IsWindows ? "ffmpeg.exe" : "ffmpeg";
        var ffmpeg = Directory.EnumerateFiles(extracted, exe, SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new IOException("The ffmpeg download did not contain ffmpeg.");

        if (Directory.Exists(target))
        {
            Directory.Delete(target, true);
        }

        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(ffmpeg)!))
        {
            var dest = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, dest, true);
            MakeExecutable(dest);
        }

        Directory.Delete(tmp, true);
        return Path.Combine(target, exe);
    }

    private static Task<bool> RunsAsync(string exe, string arg, CancellationToken cancellationToken)
        => RunsAsync(exe, new[] { arg }, cancellationToken);

    /// <summary>
    /// Runs a program and reports whether it exited successfully (false if it doesn't exist or can't start).
    /// </summary>
    private static async Task<bool> RunsAsync(string exe, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        if (exe.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) && !File.Exists(exe))
        {
            return false;
        }

        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            // Drain output so a chatty program can't block on a full pipe.
            var drainOut = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var drainErr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(drainOut, drainErr).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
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
