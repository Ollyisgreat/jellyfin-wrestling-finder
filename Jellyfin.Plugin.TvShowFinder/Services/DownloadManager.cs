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

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Runs yt-dlp downloads in the background and tracks their progress; if a link is dead it tries another copy of the episode.
/// </summary>
public class DownloadManager
{
    private static readonly Regex ProgressRegex = new(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly ILogger<DownloadManager> _logger;
    private readonly YtDlpLocator _ytDlp;
    private readonly FfmpegLocator _ffmpeg;
    private readonly JsRuntimeLocator _js;
    private readonly EpisodeSearchService _search;
    private readonly ShowGuide _guide;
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
    /// <param name="search">Episode search (to find another copy if a link is dead).</param>
    /// <param name="guide">Show guide.</param>
    public DownloadManager(ILogger<DownloadManager> logger, YtDlpLocator ytDlp, FfmpegLocator ffmpeg, JsRuntimeLocator js, ILibraryManager libraryManager, EpisodeSearchService search, ShowGuide guide)
    {
        _search = search;
        _guide = guide;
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
    /// Lists the subfolders inside a library folder.
    /// </summary>
    /// <param name="folder">Library folder.</param>
    /// <returns>Subfolder names, sorted.</returns>
    public List<string> GetSubfolders(string folder)
    {
        if (!IsLibraryFolder(folder) || !Directory.Exists(folder))
        {
            return new List<string>();
        }

        return Directory.EnumerateDirectories(folder)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n) && !n!.StartsWith('.') && !n.StartsWith('@') && !n.StartsWith('#')
                        && !n.Equals("Season", StringComparison.OrdinalIgnoreCase)
                        && !Regex.IsMatch(n, @"^(Season \d+|Specials|extras|trailers)$", RegexOptions.IgnoreCase))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Works out the folder and file name a request will be saved as:
    /// Library/[Subfolder/]Show/Season 01/Show - S01E03, or into the show's existing folder if it's already in the library.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>Output folder, file name without extension, and the path for display.</returns>
    public (string Folder, string BaseName, string Relative) PlanPath(DownloadRequest request)
    {
        if (request.Season < 0 || request.Episode <= 0)
        {
            throw new ArgumentException("Pick an episode.");
        }

        var show = SafeName(string.IsNullOrWhiteSpace(request.Name) ? "TV Show" : request.Name);
        var seasonFolder = SeasonFolder(request.SeasonFolderStyle, request.Season);
        var baseName = $"{show} - S{request.Season:00}E{request.Episode:00}";

        if (!string.IsNullOrWhiteSpace(request.SeriesPath))
        {
            var seriesPath = request.SeriesPath.Trim();
            var seriesName = Path.GetFileName(seriesPath.TrimEnd('/', '\\'));
            return (Path.Combine(seriesPath, seasonFolder), baseName, seriesName + "/" + seasonFolder + "/" + baseName);
        }

        var library = (request.Folder ?? string.Empty).Trim();
        var sub = SafeFolderName(request.Subfolder);
        var showFolder = sub.Length > 0 ? Path.Combine(library, sub, show) : Path.Combine(library, show);
        var rel = (sub.Length > 0 ? sub + "/" : string.Empty) + $"{show}/{seasonFolder}/{baseName}";
        return (Path.Combine(showFolder, seasonFolder), baseName, rel);
    }

    /// <summary>
    /// "Season 00" style + 3 → "Season 03"; season 0 → "Specials".
    /// </summary>
    private static string SeasonFolder(string? style, int season)
    {
        if (season == 0)
        {
            return "Specials";
        }

        var m = Regex.Match(string.IsNullOrWhiteSpace(style) ? "Season 00" : style, @"^(.*?)(0+)$");
        return m.Success
            ? m.Groups[1].Value + season.ToString(m.Groups[2].Value, CultureInfo.InvariantCulture)
            : "Season " + season.ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Queues a download.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>The new job.</returns>
    public DownloadJob Start(DownloadRequest request)
    {
        var config = Plugin.Instance!.Configuration;
        if (!string.IsNullOrWhiteSpace(request.SeriesPath))
        {
            if (!IsInsideLibrary(request.SeriesPath))
            {
                throw new ArgumentException("That show folder isn't inside one of your Jellyfin libraries.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Folder))
            {
                throw new InvalidOperationException("Choose a library folder to save into.");
            }

            request.Folder = request.Folder.Trim();
            if (!IsLibraryFolder(request.Folder))
            {
                throw new ArgumentException("That folder isn't one of your Jellyfin library folders.");
            }
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            throw new ArgumentException("Invalid video URL.");
        }

        var (outputFolder, baseName, relative) = PlanPath(request);

        if (FindExisting(outputFolder, baseName) is { } existing)
        {
            throw new InvalidOperationException("Already in your library: " + existing);
        }

        if (_jobs.Values.Any(j => j.Status is "Queued" or "Downloading"
                                  && string.Equals(j.OutputFolder, outputFolder, StringComparison.Ordinal)
                                  && string.Equals(j.BaseName, baseName, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("That's already downloading.");
        }

        if (string.IsNullOrWhiteSpace(request.SeriesPath))
        {
            config.DownloadPath = request.Folder;
            config.LastSubfolder = SafeFolderName(request.Subfolder);
            Plugin.Instance.SaveConfiguration();
        }

        var job = new DownloadJob
        {
            Title = baseName,
            BaseName = baseName,
            Target = relative,
            Url = request.Url,
            OutputFolder = outputFolder,
            Request = request
        };
        _jobs[job.Id] = job;

        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    private bool IsLibraryFolder(string folder) =>
        GetLibraryFolders().Any(f => string.Equals(f.Path.TrimEnd('/', '\\'), folder.Trim().TrimEnd('/', '\\'), StringComparison.Ordinal));

    private bool IsInsideLibrary(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        return !full.Split('/', '\\').Contains("..")
               && GetLibraryFolders().Any(f => full.StartsWith(Path.GetFullPath(f.Path).TrimEnd('/', '\\') + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static readonly string[] VideoExtensions = { ".mkv", ".mp4", ".webm", ".avi", ".m4v", ".mov", ".ts", ".flv", ".wmv", ".mpg", ".mpeg" };

    private static string? FindExisting(string folder, string baseName)
    {
        if (!Directory.Exists(folder))
        {
            return null;
        }

        return Directory.EnumerateFiles(folder, baseName + ".*")
            .FirstOrDefault(f => VideoExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)
                                 && string.Equals(Path.GetFileNameWithoutExtension(f), baseName, StringComparison.Ordinal));
    }

    private async Task RunAsync(DownloadJob job)
    {
        await _concurrency.WaitAsync().ConfigureAwait(false);
        var createdFolders = new List<string>();
        try
        {
            var config = Plugin.Instance!.Configuration;
            job.Status = "Downloading";
            job.Message = "Starting…";
            createdFolders = CreateFolders(job.OutputFolder);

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
                "-o", Path.Combine(job.OutputFolder, job.BaseName + ".%(ext)s"),
                "--no-write-thumbnail",
                "--no-embed-thumbnail",
                "--no-embed-metadata",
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
                });
            }
            else
            {
                // No ffmpeg: only formats that are already a single file (may be lower quality).
                args.AddRange(new[]
                {
                    "-f", $"b[height<={h}][acodec!=none][vcodec!=none]/b[acodec!=none][vcodec!=none]/b",
                });
            }

            var baseArgs = args;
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

            async Task<(int Code, string Output)> RunUrlAsync(string url)
            {
                var urlArgs = new List<string>(baseArgs);

                // Internet Archive items can hold several files; take the first video only.
                if (url.Contains("archive.org", StringComparison.OrdinalIgnoreCase))
                {
                    urlArgs.AddRange(new[] { "--playlist-items", "1" });
                }
                else
                {
                    urlArgs.Add("--no-playlist");
                }

                urlArgs.Add(url);
                var result = await YtDlpLocator.RunAsync(exe, urlArgs, onLine, CancellationToken.None).ConfigureAwait(false);

                // YouTube's "not a bot" check sometimes only applies to some of its player types; try others once.
                if (result.ExitCode != 0 && IsBotCheck(result.Output))
                {
                    job.Message = "YouTube asked for a bot check, trying another way…";
                    urlArgs.Insert(urlArgs.Count - 1, "--extractor-args");
                    urlArgs.Insert(urlArgs.Count - 1, "youtube:player_client=tv,web_safari,mweb");
                    result = await YtDlpLocator.RunAsync(exe, urlArgs, onLine, CancellationToken.None).ConfigureAwait(false);
                }

                return result;
            }

            var (code, output) = await RunUrlAsync(job.Url).ConfigureAwait(false);

            // Dead link (taken down, private, 403/404)? Wait and try once more, then try other copies of the same show.
            if (code != 0 && IsUnavailable(output))
            {
                job.Message = "That copy didn't load (" + UnavailableReason(output) + "). Trying again in 20 seconds…";
                await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                DeletePartials(job);
                (code, output) = await RunUrlAsync(job.Url).ConfigureAwait(false);
            }

            if (code != 0 && IsUnavailable(output))
            {
                var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { job.Url };
                job.Message = "That copy is gone (" + UnavailableReason(output) + "). Looking for another copy…";
                var alternatives = await FindAlternativesAsync(job, tried).ConfigureAwait(false);
                if (alternatives.Count == 0)
                {
                    output += "\nERROR: That copy is no longer available (" + UnavailableReason(output) + ") and no other copy was found. Try searching for it again later.";
                }

                foreach (var alt in alternatives)
                {
                    DeletePartials(job);
                    job.Progress = 0;
                    job.Message = "Trying another copy: " + alt.Source + "…";
                    _logger.LogInformation("{Name}: {OldUrl} unavailable, trying {NewUrl}", job.BaseName, job.Url, alt.Url);
                    job.Url = alt.Url;
                    job.Request.Url = alt.Url;
                    (code, output) = await RunUrlAsync(alt.Url).ConfigureAwait(false);
                    if (code == 0 || !IsUnavailable(output))
                    {
                        break;
                    }
                }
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
                CleanUp(job, createdFolders);
                return;
            }

            job.Progress = 100;
            job.Status = "Completed";
            job.Message = "Saved as " + (FindExisting(job.OutputFolder, job.BaseName) ?? job.Target);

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
            CleanUp(job, createdFolders);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private static readonly Regex UnavailableRegex = new(
        @"HTTP Error (403|404|410)|Video unavailable|This video (is private|has been removed|is no longer available)|Private video|no longer available|account associated with this video has been terminated|removed for violating|copyright (claim|grounds)|not available in your country|blocked it in your country|item is not available|Unable to download webpage: HTTP Error",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsUnavailable(string output) => !IsBotCheck(output) && UnavailableRegex.IsMatch(output);

    private static string UnavailableReason(string output)
    {
        var m = Regex.Match(output, @"HTTP Error (\d{3})");
        if (m.Success)
        {
            return "error " + m.Groups[1].Value;
        }

        return Regex.IsMatch(output, "private", RegexOptions.IgnoreCase) ? "private"
            : Regex.IsMatch(output, "country", RegexOptions.IgnoreCase) ? "blocked in your country"
            : "removed";
    }

    private static void DeletePartials(DownloadJob job)
    {
        try
        {
            if (Directory.Exists(job.OutputFolder))
            {
                foreach (var f in Directory.EnumerateFiles(job.OutputFolder, job.BaseName + ".*"))
                {
                    File.Delete(f);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Finds other copies of the same episode that look right.
    /// </summary>
    private async Task<List<VideoResult>> FindAlternativesAsync(DownloadJob job, HashSet<string> tried)
    {
        try
        {
            if (job.Request.ShowId <= 0)
            {
                return new List<VideoResult>();
            }

            var (show, episodes) = await _guide.GetAsync(job.Request.ShowId, CancellationToken.None).ConfigureAwait(false);
            var ep = episodes.FirstOrDefault(e => e.Season == job.Request.Season && e.Number == job.Request.Episode);
            if (ep == null)
            {
                return new List<VideoResult>();
            }

            var singleSeason = episodes.Where(e => e.Season > 0).Select(e => e.Season).Distinct().Count() == 1;
            var results = await _search.SearchAsync(show, ep, singleSeason, false, CancellationToken.None).ConfigureAwait(false);
            return results.Where(r => r.Viable && !tried.Contains(r.Url)).Take(4).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't look for another copy of {Name}", job.BaseName);
            return new List<VideoResult>();
        }
    }

    private static bool IsBotCheck(string output) =>
        output.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a folder and any missing parents; returns the ones it created (deepest first) so they can be removed on failure.
    /// </summary>
    private static List<string> CreateFolders(string folder)
    {
        var created = new List<string>();
        var current = folder;
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            created.Add(current);
            current = Path.GetDirectoryName(current);
        }

        Directory.CreateDirectory(folder);
        return created;
    }

    /// <summary>
    /// After a failed download, removes the half-downloaded files and any folders this job created.
    /// </summary>
    private void CleanUp(DownloadJob job, List<string> createdFolders)
    {
        try
        {
            if (Directory.Exists(job.OutputFolder))
            {
                foreach (var f in Directory.EnumerateFiles(job.OutputFolder, job.BaseName + ".*"))
                {
                    File.Delete(f);
                }
            }

            foreach (var dir in createdFolders)
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not clean up after failed download of {Name}", job.BaseName);
        }
    }

    /// <summary>
    /// Makes a name safe for a file or folder on any OS while keeping it readable:
    /// "NXT TakeOver: Brooklyn" becomes "NXT TakeOver - Brooklyn".
    /// </summary>
    /// <param name="name">Name.</param>
    /// <returns>Safe name.</returns>
    internal static string SafeName(string name)
    {
        var s = name.Trim();
        s = Regex.Replace(s, @"\s*:\s*", " - ");
        s = Regex.Replace(s, @"\s*[/\\|]\s*", " - ");
        s = s.Replace('"', '\'').Replace("?", string.Empty, StringComparison.Ordinal).Replace("*", string.Empty, StringComparison.Ordinal)
             .Replace("<", string.Empty, StringComparison.Ordinal).Replace(">", string.Empty, StringComparison.Ordinal);
        s = new string(s.Where(c => !char.IsControl(c)).ToArray());
        s = Regex.Replace(s, @"\s+", " ");
        s = Regex.Replace(s, @"( - )+", " - ").Trim().Trim('-').Trim().TrimEnd('.').Trim();
        return s.Length == 0 ? "Wrestling" : s;
    }

    private static string SafeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var s = SafeName(name);
        if (s is "." or "..")
        {
            throw new ArgumentException("That folder name isn't allowed.");
        }

        return s;
    }
}
