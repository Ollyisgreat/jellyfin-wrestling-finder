using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Runs yt-dlp downloads in the background and tracks their progress.
/// </summary>
public class DownloadManager
{
    private static readonly Regex ProgressRegex = new(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly ILogger<DownloadManager> _logger;
    private readonly YtDlpLocator _ytDlp;
    private readonly FfmpegLocator _ffmpeg;
    private readonly JsRuntimeLocator _js;
    private readonly ILibraryManager _libraryManager;
    private readonly SemaphoreSlim _concurrency = new(2, 2);

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadManager"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="ytDlp">yt-dlp locator.</param>
    /// <param name="ffmpeg">ffmpeg locator.</param>
    /// <param name="js">JavaScript runtime locator.</param>
    /// <param name="libraryManager">Library manager.</param>
    public DownloadManager(ILogger<DownloadManager> logger, YtDlpLocator ytDlp, FfmpegLocator ffmpeg, JsRuntimeLocator js, ILibraryManager libraryManager)
    {
        _js = js;
        _logger = logger;
        _ytDlp = ytDlp;
        _ffmpeg = ffmpeg;
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Gets all jobs, newest first.
    /// </summary>
    /// <returns>Jobs.</returns>
    public IEnumerable<DownloadJob> GetJobs() => _jobs.Values.OrderByDescending(j => j.Started);

    /// <summary>
    /// Removes finished jobs from the list.
    /// </summary>
    public void ClearFinished()
    {
        foreach (var j in _jobs.Values.Where(j => j.Status is "Completed" or "Failed"))
        {
            _jobs.TryRemove(j.Id, out _);
        }
    }

    /// <summary>
    /// Gets every folder of every Jellyfin library.
    /// </summary>
    /// <returns>Library folders.</returns>
    public List<LibraryFolder> GetLibraryFolders() =>
        _libraryManager.GetVirtualFolders()
            .SelectMany(v => (v.Locations ?? Array.Empty<string>()).Select(l => new LibraryFolder { Library = v.Name, Path = l }))
            .OrderBy(f => f.Library, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Queues a download.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>The new job.</returns>
    public DownloadJob Start(DownloadRequest request)
    {
        var config = Plugin.Instance!.Configuration;
        var folder = string.IsNullOrWhiteSpace(request.Folder) ? config.DownloadPath : request.Folder.Trim();
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new InvalidOperationException("Choose a library folder to save into.");
        }

        if (!string.Equals(folder, config.DownloadPath, StringComparison.Ordinal)
            && !GetLibraryFolders().Any(f => string.Equals(f.Path, folder, StringComparison.Ordinal)))
        {
            throw new ArgumentException("That folder isn't one of your Jellyfin library folders.");
        }

        // Remember the choice so it's pre-selected next time.
        if (!string.Equals(folder, config.DownloadPath, StringComparison.Ordinal))
        {
            config.DownloadPath = folder;
            Plugin.Instance.SaveConfiguration();
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            throw new ArgumentException("Invalid video URL.");
        }

        var name = SafeName(string.IsNullOrWhiteSpace(request.EventName) ? "Wrestling Event" : request.EventName);
        var job = new DownloadJob
        {
            EventName = name,
            Url = request.Url,
            OutputFolder = Path.Combine(folder, name),
            Folder = folder
        };
        _jobs[job.Id] = job;

        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    private async Task RunAsync(DownloadJob job)
    {
        await _concurrency.WaitAsync().ConfigureAwait(false);
        try
        {
            var config = Plugin.Instance!.Configuration;
            job.Status = "Downloading";
            job.Message = "Starting…";
            Directory.CreateDirectory(job.OutputFolder);

            var exe = await _ytDlp.GetAsync(CancellationToken.None).ConfigureAwait(false);
            job.Message = "Checking for yt-dlp updates…";
            await _ytDlp.UpdateIfStaleAsync(CancellationToken.None).ConfigureAwait(false);
            job.Message = "Finding ffmpeg (first run may download it)…";
            var ffmpeg = await _ffmpeg.GetAsync(CancellationToken.None).ConfigureAwait(false);
            var h = config.MaxHeight > 0 ? config.MaxHeight : 1080;
            var args = YtDlpLocator.CommonArgs();

            // YouTube needs a JavaScript runtime (Deno) since yt-dlp 2025.11.12; older yt-dlp doesn't know the option.
            var version = await YtDlpLocator.GetVersionAsync(exe, CancellationToken.None).ConfigureAwait(false);
            if (string.CompareOrdinal(version, "2025.11.12") >= 0)
            {
                job.Message = "Setting up YouTube support (first run downloads Deno)…";
                args.AddRange(await _js.GetArgsAsync(CancellationToken.None).ConfigureAwait(false));
            }
            else if (job.Url.Contains("youtu", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("yt-dlp {Version} is too old for YouTube; update it", version);
            }

            args.AddRange(new[]
            {
                "--newline",
                "--no-part",
                "-o", Path.Combine(job.OutputFolder, job.EventName + ".%(ext)s"),
            });

            if (ffmpeg != null)
            {
                // A bare "ffmpeg" means it's on PATH, which yt-dlp finds by itself.
                if (ffmpeg.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) || ffmpeg.Contains('/', StringComparison.Ordinal))
                {
                    args.AddRange(new[] { "--ffmpeg-location", ffmpeg });
                }

                // Best quality: separate video + audio streams joined by ffmpeg.
                args.AddRange(new[]
                {
                    "-f", $"bv*[height<={h}]+ba/b[height<={h}]/bv*+ba/b",
                    "--merge-output-format", "mkv",
                    "--write-thumbnail", "--convert-thumbnails", "jpg",
                    "-o", "thumbnail:" + Path.Combine(job.OutputFolder, "poster.%(ext)s"),
                });
            }
            else
            {
                // No ffmpeg: only formats that are already a single file (may be lower quality).
                args.AddRange(new[]
                {
                    "-f", $"b[height<={h}][acodec!=none][vcodec!=none]/b[acodec!=none][vcodec!=none]/b",
                    "--write-thumbnail",
                    "-o", "thumbnail:" + Path.Combine(job.OutputFolder, "poster.%(ext)s"),
                });
            }

            // Internet Archive items can hold several files; take the first video only.
            if (job.Url.Contains("archive.org", StringComparison.OrdinalIgnoreCase))
            {
                args.AddRange(new[] { "--playlist-items", "1" });
            }
            else
            {
                args.Add("--no-playlist");
            }

            args.Add(job.Url);

            Action<string> onLine = line =>
            {
                var m = ProgressRegex.Match(line);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                {
                    job.Progress = p;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    job.Message = line.Length > 300 ? line[..300] : line;
                }
            };

            var (code, output) = await YtDlpLocator.RunAsync(exe, args, onLine, CancellationToken.None).ConfigureAwait(false);

            // YouTube's "not a bot" check sometimes only applies to some of its player types; try others once.
            if (code != 0 && IsBotCheck(output))
            {
                job.Message = "YouTube asked for a bot check, trying another way…";
                var retryArgs = new List<string>(args);
                retryArgs.Insert(retryArgs.Count - 1, "--extractor-args");
                retryArgs.Insert(retryArgs.Count - 1, "youtube:player_client=tv,web_safari,mweb");
                (code, output) = await YtDlpLocator.RunAsync(exe, retryArgs, onLine, CancellationToken.None).ConfigureAwait(false);
            }

            if (code != 0)
            {
                job.Status = "Failed";
                var err = output.Split('\n').LastOrDefault(l => l.Contains("ERROR", StringComparison.Ordinal));
                job.Message = err ?? $"yt-dlp exited with code {code}";
                if (output.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase))
                {
                    job.Message = "YouTube didn't offer a downloadable version. Tap Settings → Update yt-dlp, then Retry. "
                                  + "If it keeps happening, try a different result (this upload may be restricted).";
                }

                if (IsBotCheck(output))
                {
                    job.Message = string.IsNullOrWhiteSpace(config.YouTubeCookies)
                        ? "YouTube is blocking your server (\"confirm you're not a bot\"). Paste your YouTube cookies in Settings → YouTube cookies, then tap Retry. Or pick an Internet Archive / Dailymotion result."
                        : "YouTube is still blocking your server. Your cookies may have expired. Export fresh ones into Settings → YouTube cookies, then tap Retry.";
                }
                _logger.LogError("Download failed for {Url}: {Output}", job.Url, output);
                return;
            }

            job.Progress = 100;
            job.Status = "Completed";
            job.Message = "Saved to " + job.OutputFolder;

            if (config.ScanLibraryAfterDownload)
            {
                _libraryManager.QueueLibraryScan();
            }
        }
        catch (Exception ex)
        {
            job.Status = "Failed";
            job.Message = ex.Message;
            _logger.LogError(ex, "Download failed for {Url}", job.Url);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private static bool IsBotCheck(string output) =>
        output.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase);

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|', '/', '\\' }).ToHashSet();
        var clean = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        clean = Regex.Replace(clean, @"\s+", " ").Trim().TrimEnd('.');
        return clean.Length == 0 ? "Wrestling Event" : clean;
    }
}
