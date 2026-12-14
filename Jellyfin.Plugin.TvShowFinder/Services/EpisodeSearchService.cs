using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Finds videos of one episode: inside the show's Internet Archive uploads first, then YouTube, Dailymotion and OK.ru.
/// </summary>
public class EpisodeSearchService
{
    private readonly ILogger<EpisodeSearchService> _logger;
    private readonly YtDlpLocator _ytDlp;
    private readonly ArchiveIndex _archive;

    /// <summary>
    /// Initializes a new instance of the <see cref="EpisodeSearchService"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="ytDlp">yt-dlp.</param>
    /// <param name="archive">Internet Archive index.</param>
    public EpisodeSearchService(ILogger<EpisodeSearchService> logger, YtDlpLocator ytDlp, ArchiveIndex archive)
    {
        _logger = logger;
        _ytDlp = ytDlp;
        _archive = archive;
    }

    /// <summary>
    /// Searches for one episode.
    /// </summary>
    /// <param name="show">Show.</param>
    /// <param name="ep">Episode.</param>
    /// <param name="singleSeason">True if the show has only one season.</param>
    /// <param name="archiveOnlyIfFound">If Internet Archive has a match, don't search YouTube/Dailymotion.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results: likely matches first.</returns>
    public async Task<List<VideoResult>> SearchAsync(ShowInfo show, EpisodeInfo ep, bool singleSeason, bool archiveOnlyIfFound, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var minPercent = Math.Clamp(config.MinLengthPercent, 0, 100);
        var results = new List<VideoResult>();

        if (config.SearchInternetArchive)
        {
            try
            {
                foreach (var f in await _archive.GetFilesAsync(show, cancellationToken).ConfigureAwait(false))
                {
                    var r = new VideoResult
                    {
                        Source = "Internet Archive" + (f.Height > 0 ? " · " + f.Height + "p" : string.Empty),
                        Title = f.ItemTitle + " · " + f.Name,
                        Url = f.Url,
                        Uploader = f.Creator,
                        Thumbnail = "https://archive.org/services/img/" + Uri.EscapeDataString(f.ItemId),
                        DurationSeconds = f.Seconds,
                        Height = f.Height
                    };
                    EpisodeMatcher.Rate(r, show.Name, ep, singleSeason, minPercent, f.Name);
                    results.Add(r);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Internet Archive search failed for {Show}", show.Name);
            }

            // Most files in a big upload are other episodes; keep matches and a few near-misses only.
            results = results.Where(r => r.Viable).OrderByDescending(r => r.Score).Take(8)
                .Concat(results.Where(r => !r.Viable && r.Score > 0).OrderByDescending(r => r.Score).Take(3))
                .ToList();
        }

        if (archiveOnlyIfFound && results.Any(r => r.Viable))
        {
            return Order(results);
        }

        var n = Math.Clamp(config.ResultsPerSource, 1, 30);
        var queries = Queries(show, ep);
        var tasks = new List<Task<List<VideoResult>>>();
        if (config.SearchYouTube)
        {
            tasks.Add(Safe("YouTube", () => SearchYouTubeAsync(queries, n, cancellationToken)));
        }

        if (config.SearchDailymotion)
        {
            tasks.Add(Safe("Dailymotion", () => SearchDailymotionAsync(queries, n, cancellationToken)));
        }

        if (config.SearchOkRu)
        {
            tasks.Add(Safe("OK.ru", async () => (await OkRuSearch.SearchAsync(_ytDlp, queries, Math.Min(n, 8), cancellationToken).ConfigureAwait(false))
                .Select(v => new VideoResult { Source = "OK.ru", Title = v.Title, Url = v.Url, DurationSeconds = v.Duration, Thumbnail = v.Thumbnail, Uploader = v.Uploader })
                .ToList()));
        }

        foreach (var r in (await Task.WhenAll(tasks).ConfigureAwait(false)).SelectMany(x => x)
                     .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            EpisodeMatcher.Rate(r, show.Name, ep, singleSeason, minPercent);
            results.Add(r);
        }

        return Order(results);
    }

    private static List<VideoResult> Order(List<VideoResult> results) =>
        results.OrderByDescending(r => r.Viable).ThenByDescending(r => r.Score).ThenByDescending(r => r.DurationSeconds).ToList();

    private static List<string> Queries(ShowInfo show, EpisodeInfo ep)
    {
        var list = new List<string>();
        var genericTitle = string.IsNullOrWhiteSpace(ep.Title) || System.Text.RegularExpressions.Regex.IsMatch(ep.Title, @"^\s*(episode|ep|part)\s*\d+\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!genericTitle)
        {
            list.Add($"{show.Name} {ep.Title}");
        }

        list.Add(ep.Season > 0 ? $"{show.Name} S{ep.Season:00}E{ep.Number:00}" : $"{show.Name} special {ep.Title}");
        return list;
    }

    private async Task<List<VideoResult>> Safe(string source, Func<Task<List<VideoResult>>> search)
    {
        try
        {
            return await search().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Source} search failed", source);
            return new List<VideoResult>();
        }
    }

    private async Task<List<VideoResult>> SearchYouTubeAsync(IEnumerable<string> queries, int n, CancellationToken ct)
    {
        var exe = await _ytDlp.GetAsync(ct).ConfigureAwait(false);
        var results = new List<VideoResult>();
        foreach (var q in queries)
        {
            var args = YtDlpLocator.CommonArgs();
            args.AddRange(new[] { "--flat-playlist", "--dump-json", "--no-warnings", "--ignore-errors", $"ytsearch{n}:{q}" });
            var (_, output) = await YtDlpLocator.RunAsync(exe, args, null, ct).ConfigureAwait(false);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.TrimStart().StartsWith('{'))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    var id = Str(e, "id");
                    if (id.Length == 0)
                    {
                        continue;
                    }

                    results.Add(new VideoResult
                    {
                        Source = "YouTube",
                        Title = Str(e, "title"),
                        Url = "https://www.youtube.com/watch?v=" + id,
                        Uploader = Str(e, "channel") is { Length: > 0 } c ? c : Str(e, "uploader"),
                        DurationSeconds = Num(e, "duration"),
                        Thumbnail = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg"
                    });
                }
                catch (JsonException)
                {
                }
            }
        }

        return results;
    }

    private static async Task<List<VideoResult>> SearchDailymotionAsync(IEnumerable<string> queries, int n, CancellationToken ct)
    {
        var results = new List<VideoResult>();
        foreach (var q in queries)
        {
            var url = "https://api.dailymotion.com/videos?fields=id,title,duration,url,owner.screenname,thumbnail_240_url&limit="
                      + n.ToString(CultureInfo.InvariantCulture) + "&search=" + Uri.EscapeDataString(q);
            using var stream = await Http.Client.GetStreamAsync(url, ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            foreach (var v in doc.RootElement.GetProperty("list").EnumerateArray())
            {
                results.Add(new VideoResult
                {
                    Source = "Dailymotion",
                    Title = Str(v, "title"),
                    Url = Str(v, "url"),
                    Uploader = Str(v, "owner.screenname"),
                    DurationSeconds = Num(v, "duration"),
                    Thumbnail = Str(v, "thumbnail_240_url")
                });
            }
        }

        return results;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
