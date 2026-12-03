using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UrlDownloader.Downloads;

/// <summary>
/// Runs yt-dlp jobs in the background (two at a time) and tracks their progress.
/// </summary>
public class DownloadManager
{
    private const string ProgressMarker = "[UDL]";
    private const string FileMarker = "[UDL-FILE]";

    private const string DefaultFormat = "bv*+ba/b";

    /// <summary>
    /// Formats tried in order when a download fails. Hosts such as ok.ru often refuse the
    /// default DASH streams ("Did not get any data blocks") but serve HLS or progressive files fine.
    /// </summary>
    private static readonly Attempt[] FallbackFormats =
    {
        new("HLS stream", "bv*[protocol^=m3u8]+ba/b[protocol^=m3u8]"),
        new("single progressive file", "b[protocol^=http]/b"),
        new("any available format", "best")
    };

    /// <summary>
    /// Extra YouTube attempts, tried first. YouTube answers 403 when a player client needs a PO token
    /// (common when signed in with cookies); its TV client doesn't, so it is the usual fix.
    /// </summary>
    private static readonly Attempt[] YouTubeFallbacks =
    {
        new("YouTube TV client", DefaultFormat, "tv"),
        new("YouTube TV client without cookies", DefaultFormat, "tv", UseCookies: false),
        new("YouTube default clients without cookies", DefaultFormat, UseCookies: false)
    };

    private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<Guid, DownloadJob> _jobs = new();
    private readonly SemaphoreSlim _slots = new(2);
    private readonly SemaphoreSlim _updateLock = new(1);
    private readonly YtDlpLocator _locator;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<DownloadManager> _logger;
    private DateTime _lastUpdateUtc = DateTime.MinValue;

    public DownloadManager(YtDlpLocator locator, ILibraryManager libraryManager, ILogger<DownloadManager> logger)
    {
        _locator = locator;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public IEnumerable<DownloadJob> Jobs => _jobs.Values.OrderByDescending(j => j.CreatedUtc);

    public DownloadJob? Get(Guid id) => _jobs.TryGetValue(id, out var job) ? job : null;

    public DownloadJob Enqueue(string url, string library, string folder, string? fileName)
    {
        var job = new DownloadJob { Url = url, Library = library, Folder = folder, FileName = fileName };
        _jobs[job.Id] = job;
        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    public bool Cancel(Guid id)
    {
        if (!_jobs.TryGetValue(id, out var job))
        {
            return false;
        }

        job.Cancellation.Cancel();
        return true;
    }

    public void ClearFinished()
    {
        foreach (var job in _jobs.Values.Where(j => j.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled))
        {
            _jobs.TryRemove(job.Id, out _);
        }
    }

    /// <summary>
    /// Splits a line like <c>--referer "https://a b/"</c> into arguments, honouring quotes.
    /// </summary>
    internal static IEnumerable<string> SplitArguments(string line)
    {
        var current = new StringBuilder();
        char? quote = null;
        var hasToken = false;
        foreach (var c in line)
        {
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    yield return current.ToString();
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            yield return current.ToString();
        }
    }

    private async Task RunAsync(DownloadJob job)
    {
        var token = job.Cancellation.Token;
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            job.Status = DownloadStatus.Cancelled;
            return;
        }

        try
        {
            job.Status = DownloadStatus.Downloading;
            Directory.CreateDirectory(job.Folder);
            await UpdateYtDlpIfDueAsync(job, token).ConfigureAwait(false);

            var configuredFormat = Plugin.Instance?.Configuration.Format;
            var first = new Attempt("default", string.IsNullOrWhiteSpace(configuredFormat) ? DefaultFormat : configuredFormat);
            var exitCode = await RunYtDlpAsync(job, first, token).ConfigureAwait(false);

            IEnumerable<Attempt> fallbacks = IsYouTube(job.Url) ? YouTubeFallbacks.Concat(FallbackFormats) : FallbackFormats;
            if (IsBotChallenge(job.Error))
            {
                // Sites behind Cloudflare turn away clients that don't look like a real browser.
                fallbacks = new[] { new Attempt("browser impersonation", first.Format, Impersonate: true) }
                    .Concat(fallbacks.Select(a => a with { Impersonate = true }));
            }

            foreach (var attempt in fallbacks)
            {
                if (exitCode == 0 || token.IsCancellationRequested || IsPermanentFailure(job.Error))
                {
                    break;
                }

                if (!attempt.UseCookies && string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.Cookies))
                {
                    // Same as an attempt already made, since there are no cookies to leave out.
                    continue;
                }

                job.AppendLog($"--- Download failed, retrying with {attempt.Label} ---");
                job.Error = null;
                job.Percent = null;
                exitCode = await RunYtDlpAsync(job, attempt, token).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                job.Status = DownloadStatus.Cancelled;
            }
            else if (exitCode == 0)
            {
                job.Status = DownloadStatus.Completed;
                job.Error = null;
                job.Percent = 100;
                if (Plugin.Instance?.Configuration.ScanLibraryWhenDone ?? true)
                {
                    _libraryManager.QueueLibraryScan();
                }
            }
            else
            {
                job.Status = DownloadStatus.Failed;
                job.Error = Explain(job) ?? $"yt-dlp exited with code {exitCode}. See the log below.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Download of {Url} failed", job.Url);
            job.Status = DownloadStatus.Failed;
            job.Error = ex is System.ComponentModel.Win32Exception
                ? "Could not start yt-dlp. Install it from the plugin page or set its path in settings."
                : ex.Message;
        }
        catch (OperationCanceledException)
        {
            job.Status = DownloadStatus.Cancelled;
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>
    /// Errors where trying another format can't help (the video itself is gone, blocked or needs a login).
    /// </summary>
    private static bool IsPermanentFailure(string? error)
    {
        if (error is null)
        {
            return false;
        }

        return error.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase)
            || error.Contains("has been deleted", StringComparison.OrdinalIgnoreCase)
            || error.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || error.Contains("removed", StringComparison.OrdinalIgnoreCase)
            || error.Contains("private", StringComparison.OrdinalIgnoreCase)
            || error.Contains("HTTP Error 404", StringComparison.OrdinalIgnoreCase)
            || IsSignInRequired(error);
    }

    private static bool IsBotChallenge(string? error)
    {
        return error is not null
            && (error.Contains("Cloudflare", StringComparison.OrdinalIgnoreCase)
                || error.Contains("generic:impersonate", StringComparison.Ordinal));
    }

    private static bool IsSignInRequired(string error)
    {
        return error.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
            || error.Contains("age-restricted", StringComparison.OrdinalIgnoreCase)
            || error.Contains("--cookies", StringComparison.Ordinal);
    }

    private static string? Explain(DownloadJob job)
    {
        var error = job.Error;
        if (error is null)
        {
            return null;
        }

        if (IsSignInRequired(error))
        {
            var hasCookies = !string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.Cookies);
            return hasCookies
                ? "The site wants you signed in and the saved cookies weren't accepted. They have probably expired: export a fresh cookies.txt and paste it into Settings → Cookies."
                : "This video needs you to be signed in (e.g. age-restricted on YouTube). Export your cookies.txt from your browser and paste it into Settings → Cookies, then try again.";
        }

        if (error.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase)
            && error.Contains("[youtube]", StringComparison.OrdinalIgnoreCase))
        {
            return error + " — YouTube gave yt-dlp no downloadable formats. This usually means Deno (which YouTube now needs) is missing or yt-dlp is out of date: click Settings → Install / update yt-dlp & Deno, then try again.";
        }

        if (IsYouTube(job.Url) && error.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase))
        {
            return error + " — YouTube refused the video data with every client tried (TV app, with and without cookies). YouTube often blocks servers in data centres such as seedboxes. Click Settings → Install / update yt-dlp & Deno and try again; if it keeps happening, YouTube is blocking this server's IP address.";
        }

        if (IsBotChallenge(error))
        {
            return error + " — the plugin already retried pretending to be a real browser, and the site's Cloudflare protection still refused this server. If the log mentions \"impersonate target\" or curl_cffi, clear Settings → yt-dlp path and click Install / update yt-dlp & Deno so the plugin uses the official yt-dlp build, which includes browser impersonation. Otherwise this site blocks servers like yours, or the link is a download page yt-dlp can't read.";
        }

        if (error.Contains("ffmpeg not found", StringComparison.OrdinalIgnoreCase)
            || error.Contains("ffprobe and ffmpeg not found", StringComparison.OrdinalIgnoreCase))
        {
            return error + " — the plugin couldn't find or download ffmpeg. Set Settings → ffmpeg path to your ffmpeg (find it with: which ffmpeg), save, and try again.";
        }

        if (error.Contains("Did not get any data blocks", StringComparison.OrdinalIgnoreCase)
            || error.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase)
            || error.Contains("country", StringComparison.OrdinalIgnoreCase))
        {
            return error + " — every format was tried. The host is refusing this server; the video is most likely blocked in your server's region or has been taken down.";
        }

        return error;
    }

    /// <summary>
    /// Keeps yt-dlp current (sites break it constantly) by running its self-updater at most every 12 hours.
    /// </summary>
    private async Task UpdateYtDlpIfDueAsync(DownloadJob job, CancellationToken token)
    {
        await _updateLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow - _lastUpdateUtc < UpdateInterval)
            {
                return;
            }

            _lastUpdateUtc = DateTime.UtcNow;
            job.AppendLog("Checking for yt-dlp updates...");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            await RunProcessAsync(job, new[] { "-U", "--no-colors" }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // A failed self-update (pip install, read-only path, offline) shouldn't stop the download.
            _logger.LogWarning(ex, "yt-dlp self-update failed");
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private static bool IsYouTube(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal);
    }

    private async Task<int> RunYtDlpAsync(DownloadJob job, Attempt attempt, CancellationToken token)
    {
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var args = new List<string>
        {
            "--newline",
            "--no-playlist",
            "--no-colors",
            "--restrict-filenames",
            "--progress-template",
            $"download:{ProgressMarker} %(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "--print",
            $"after_move:{FileMarker} %(filepath)s",
            "--no-simulate",
            "-f",
            attempt.Format,
            "-P",
            job.Folder,
            "-o",
            OutputTemplateFor(job, config)
        };

        // Many video hosts refuse stream requests that don't look like they came from their own page.
        // YouTube's extractor sets its own headers, and an extra Referer can get its video servers to refuse.
        if (!IsYouTube(job.Url) && Uri.TryCreate(job.Url, UriKind.Absolute, out var uri))
        {
            args.Add("--referer");
            args.Add(uri.GetLeftPart(UriPartial.Authority) + "/");
        }

        // YouTube only hands out video formats to clients that can run its JavaScript challenges.
        var deno = await _locator.GetDenoAsync(token).ConfigureAwait(false);
        if (deno is not null)
        {
            args.Add("--js-runtimes");
            args.Add("deno:" + deno);
        }

        // Lets yt-dlp fetch its challenge-solver script if this yt-dlp build doesn't include it.
        args.Add("--remote-components");
        args.Add("ejs:github");

        if (attempt.Impersonate)
        {
            args.Add("--extractor-args");
            args.Add("generic:impersonate");
        }

        if (attempt.PlayerClient is not null)
        {
            args.Add("--extractor-args");
            args.Add("youtube:player_client=" + attempt.PlayerClient);
        }

        var cookiesFile = attempt.UseCookies ? _locator.PrepareCookiesFile() : null;
        if (cookiesFile is not null)
        {
            args.Add("--cookies");
            args.Add(cookiesFile);
        }

        if (config.RemuxToMp4)
        {
            args.Add("--remux-video");
            args.Add("mp4/mkv");
        }

        var ffmpeg = await _locator.GetFfmpegAsync(token).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(ffmpeg))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpeg);
        }

        foreach (var line in (config.ExtraArguments ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            args.AddRange(SplitArguments(line));
        }

        args.Add("--");
        args.Add(job.Url);

        _logger.LogInformation("Starting yt-dlp for {Url} into {Folder} ({Attempt})", job.Url, job.Folder, attempt.Label);
        return await RunProcessAsync(job, args, token).ConfigureAwait(false);
    }

    private static string OutputTemplateFor(DownloadJob job, Configuration.PluginConfiguration config)
    {
        if (!string.IsNullOrEmpty(job.FileName))
        {
            // '%' is yt-dlp's template character, so a literal one has to be doubled.
            return job.FileName.Replace("%", "%%", StringComparison.Ordinal) + ".%(ext)s";
        }

        return string.IsNullOrWhiteSpace(config.OutputTemplate) ? "%(title)s.%(ext)s" : config.OutputTemplate;
    }

    private async Task<int> RunProcessAsync(DownloadJob job, IEnumerable<string> args, CancellationToken token)
    {
        var psi = new ProcessStartInfo(_locator.ResolveYtDlp())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // ArgumentList passes each value verbatim, so a pasted URL can never be interpreted as extra flags or shell syntax.
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => HandleLine(job, e.Data);
        process.ErrorDataReceived += (_, e) => HandleLine(job, e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            return -1;
        }

        return process.ExitCode;
    }

    private static void HandleLine(DownloadJob job, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (line.StartsWith(ProgressMarker, StringComparison.Ordinal))
        {
            var parts = line[ProgressMarker.Length..].Split('|');
            if (parts.Length == 3)
            {
                if (double.TryParse(parts[0].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                {
                    job.Percent = pct;
                }

                job.Speed = parts[1].Trim();
                job.Eta = parts[2].Trim();
            }

            return;
        }

        if (line.StartsWith(FileMarker, StringComparison.Ordinal))
        {
            var path = line[FileMarker.Length..].Trim();
            lock (job.Files)
            {
                job.Files.Add(path);
            }

            job.AppendLog("Saved: " + path);
            return;
        }

        if (line.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            job.Error = line;
        }

        job.AppendLog(line);
    }
}

/// <summary>
/// One way of asking yt-dlp for a video: a format selector, optionally a YouTube player client, with or without cookies.
/// </summary>
internal sealed record Attempt(string Label, string Format, string? PlayerClient = null, bool UseCookies = true, bool Impersonate = false);
