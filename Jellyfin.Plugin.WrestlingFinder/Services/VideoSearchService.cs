using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Searches YouTube, the Internet Archive and Dailymotion for an event or a weekly-show episode, and rates each result.
/// </summary>
public class VideoSearchService
{
    private static readonly string[] BadWords =
    {
        "highlight", "highlights", "preview", "predictions", "prediction", "reaction", "review", "recap",
        "results", "kickoff", "pre-show", "preshow", "press conference", "post-show", "postshow", "breakdown",
        "trailer", "promo", "2k", "w2k", "simulation", "fantasy", "live stream reaction", "watch along", "watchalong"
    };

    private static readonly string[] GoodWords = { "full show", "full event", "full ppv", "full pay-per-view", "full ple", "complete", "entire show" };

    private readonly ILogger<VideoSearchService> _logger;
    private readonly YtDlpLocator _ytDlp;
    private readonly CatalogueService _catalogue;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoSearchService"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="ytDlp">yt-dlp locator.</param>
    /// <param name="catalogue">Built-in catalogue.</param>
    public VideoSearchService(ILogger<VideoSearchService> logger, YtDlpLocator ytDlp, CatalogueService catalogue)
    {
        _catalogue = catalogue;
        _logger = logger;
        _ytDlp = ytDlp;
    }

    /// <summary>
    /// Searches all enabled sources.
    /// </summary>
    /// <param name="eventName">The resolved event name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>All results, viable full-length ones first, then by score.</returns>
    public async Task<List<VideoResult>> SearchAsync(string eventName, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var all = await RunSourcesAsync(
            new[] { eventName + " full show", eventName },
            eventName,
            new[] { eventName },
            cancellationToken).ConfigureAwait(false);

        foreach (var r in all)
        {
            Rate(r, eventName, config.MinDurationMinutes);
        }

        return MergeCatalogue(_catalogue.FindEvent(eventName), all);
    }

    /// <summary>
    /// Searches all enabled sources for one episode of a weekly show.
    /// </summary>
    /// <param name="show">Full show name, e.g. "WWE Raw".</param>
    /// <param name="date">Air date.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="catalogueOnlyIfFound">If true and the catalogue has this episode, don't search the web.</param>
    /// <returns>Catalogue matches first, then web results that match the date and are long enough.</returns>
    public async Task<List<VideoResult>> SearchEpisodeAsync(string show, DateTime date, CancellationToken cancellationToken, bool catalogueOnlyIfFound = false)
    {
        var config = Plugin.Instance!.Configuration;
        var fromCatalogue = _catalogue.FindEpisode(show, date);
        if (catalogueOnlyIfFound && fromCatalogue.Any(r => r.Viable))
        {
            return fromCatalogue;
        }

        var inv = CultureInfo.InvariantCulture;
        var longDate = date.ToString("MMMM d yyyy", inv);      // March 4 2024
        var ukDate = date.ToString("d MMMM yyyy", inv);        // 4 March 2024
        var isoDate = date.ToString("yyyy-MM-dd", inv);        // 2024-03-04
        var usShort = date.ToString("M/d/yy", inv);            // 3/4/24

        var archiveDates = DateForms(date)
            .Where(d => d.Contains(date.Year.ToString(inv), StringComparison.Ordinal) || d.Length >= 6)
            .Select(d => "\"" + d.Replace("\"", string.Empty, StringComparison.Ordinal) + "\"")
            .Distinct()
            .Take(12);
        var archiveQuery = $"({show}) AND ({string.Join(" OR ", archiveDates)})";

        var all = await RunSourcesAsync(
            new[] { $"{show} {longDate}", $"{show} {ukDate}", $"{show} {usShort}" },
            archiveQuery,
            new[] { $"{show} {longDate}", $"{show} {isoDate}" },
            cancellationToken).ConfigureAwait(false);

        foreach (var r in all)
        {
            RateEpisode(r, show, date, config.MinEpisodeMinutes);
        }

        return MergeCatalogue(fromCatalogue, all);
    }

    /// <summary>
    /// Puts catalogue matches first, then web results, without listing the same link twice.
    /// </summary>
    private static List<VideoResult> MergeCatalogue(List<VideoResult> catalogue, List<VideoResult> web)
    {
        var seen = new HashSet<string>(catalogue.Select(c => NormaliseUrl(c.Url)), StringComparer.OrdinalIgnoreCase);
        var webSorted = web.Where(w => !seen.Contains(NormaliseUrl(w.Url)))
            .OrderByDescending(r => r.Viable).ThenByDescending(r => r.Score).ThenByDescending(r => r.DurationSeconds);
        return catalogue.OrderByDescending(r => r.Viable).ThenByDescending(r => r.Score)
            .Concat(webSorted)
            .ToList();
    }

    private static string NormaliseUrl(string url) =>
        url.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
           .Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase).TrimEnd('/');

    private async Task<List<VideoResult>> RunSourcesAsync(IEnumerable<string> youTubeQueries, string archiveQuery, IEnumerable<string> dailymotionQueries, CancellationToken ct)
    {
        var config = Plugin.Instance!.Configuration;
        var n = Math.Clamp(config.ResultsPerSource, 1, 50);
        var tasks = new List<Task<List<VideoResult>>>();

        if (config.SearchYouTube)
        {
            tasks.Add(Safe("YouTube", () => SearchYouTubeAsync(youTubeQueries, n, ct)));
        }

        if (config.SearchInternetArchive)
        {
            tasks.Add(Safe("Internet Archive", () => SearchArchiveAsync(archiveQuery, n, ct)));
        }

        if (config.SearchDailymotion)
        {
            tasks.Add(Safe("Dailymotion", () => SearchDailymotionAsync(dailymotionQueries, n, ct)));
        }

        if (config.SearchOkRu)
        {
            tasks.Add(Safe("OK.ru", () => SearchOkRuAsync(dailymotionQueries, Math.Min(n, 8), ct)));
        }

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).SelectMany(x => x)
            .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// All the ways a date might be written in a video title, lower-case.
    /// </summary>
    /// <param name="d">Date.</param>
    /// <returns>Date strings.</returns>
    internal static List<string> DateForms(DateTime d)
    {
        var inv = CultureInfo.InvariantCulture;
        var forms = new List<string>();
        foreach (var f in new[]
                 {
                     "yyyy-MM-dd", "yyyy.MM.dd", "yyyy/MM/dd", "yyyy MM dd", "yyyyMMdd",
                     "MM/dd/yyyy", "M/d/yyyy", "MM.dd.yyyy", "MM-dd-yyyy", "M.d.yyyy", "M-d-yyyy",
                     "dd/MM/yyyy", "d/M/yyyy", "dd.MM.yyyy", "dd-MM-yyyy", "d.M.yyyy",
                     "MM/dd/yy", "M/d/yy", "MM.dd.yy", "M.d.yy", "MM-dd-yy", "M-d-yy",
                     "dd/MM/yy", "d/M/yy", "dd.MM.yy", "d.M.yy", "dd-MM-yy",
                     "MMMM d yyyy", "MMM d yyyy", "d MMMM yyyy", "d MMM yyyy",
                     "MMMM dd yyyy", "MMM dd yyyy", "dd MMMM yyyy", "dd MMM yyyy",
                     "MMMM d", "MMM d", "d MMMM", "d MMM"
                 })
        {
            forms.Add(d.ToString(f, inv).ToLowerInvariant());
        }

        // "Sept" is common for September.
        if (d.Month == 9)
        {
            forms.AddRange(forms.Where(x => x.Contains("sep ", StringComparison.Ordinal)).Select(x => x.Replace("sep ", "sept ", StringComparison.Ordinal)).ToList());
        }

        return forms.Distinct().ToList();
    }

    /// <summary>
    /// Scores a result for a weekly-show episode: must be the right show, the right date and long enough.
    /// </summary>
    /// <param name="r">Result.</param>
    /// <param name="show">Show name.</param>
    /// <param name="date">Air date.</param>
    /// <param name="minMinutes">Minimum length in minutes.</param>
    internal static void RateEpisode(VideoResult r, string show, DateTime date, int minMinutes)
    {
        // Normalise: lower-case, "4th" -> "4", drop commas and brackets, collapse spaces.
        var title = r.Title.ToLowerInvariant();
        title = Regex.Replace(title, @"\b(\d{1,2})(st|nd|rd|th)\b", "$1");
        title = Regex.Replace(title, @"[,()\[\]|]", " ");
        title = Regex.Replace(title, @"\s+", " ");

        // Ignore the promotion word when checking the show ("WWE Raw" matches "Monday Night RAW").
        var showTokens = Regex.Matches(show.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value)
            .Where(t => t.Length > 1 && t is not ("wwe" or "wwf" or "aew" or "tna" or "wcw" or "roh" or "the"))
            .Distinct().ToList();
        var showMatch = showTokens.Count == 0 || showTokens.All(t => Regex.IsMatch(title, @"\b" + Regex.Escape(t) + @"\b"));

        var forms = DateForms(date);
        var hasYear = title.Contains(date.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                      || Regex.IsMatch(title, @"\b" + (date.Year % 100).ToString("00", CultureInfo.InvariantCulture) + @"\b");

        // Month-and-day forms without a year only count if the title has no other year in it.
        var otherYear = Regex.Matches(title, @"\b(19|20)\d{2}\b").Any(m => m.Value != date.Year.ToString(CultureInfo.InvariantCulture));
        var dateMatch = forms.Any(f =>
        {
            var hasYearInForm = Regex.IsMatch(f, @"\d{2,4}$") && f.Count(char.IsDigit) > 2 || f.Contains(date.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            if (!hasYearInForm && otherYear)
            {
                return false;
            }

            return Regex.IsMatch(title, @"(?<![0-9a-z])" + Regex.Escape(f) + @"(?![0-9])");
        });

        // A title with some other full date in it is a different episode.
        var anyDate = Regex.IsMatch(title, @"\b\d{1,4}[./-]\d{1,2}[./-]\d{2,4}\b")
                      || Regex.IsMatch(title, @"\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.? \d{1,2}\b")
                      || Regex.IsMatch(title, @"\b\d{1,2} (jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\b");

        var score = 0;
        score += showMatch ? 30 : -30;
        score += dateMatch ? 50 : anyDate ? -50 : 0;
        if (hasYear)
        {
            score += 5;
        }

        if (GoodWords.Any(w => title.Contains(w, StringComparison.Ordinal)) || title.Contains("full episode", StringComparison.Ordinal))
        {
            score += 15;
        }

        var bad = BadWords.FirstOrDefault(w => Regex.IsMatch(title, @"\b" + Regex.Escape(w) + @"\b"));
        if (bad != null)
        {
            score -= 25;
        }

        var minutes = r.DurationSeconds / 60.0;
        if (minutes >= minMinutes)
        {
            score += 10;
        }

        var notes = new List<string>();
        if (r.DurationSeconds <= 0)
        {
            notes.Add("length unknown");
        }
        else if (minutes < minMinutes)
        {
            notes.Add($"only {Math.Round(minutes)} min");
        }

        if (!dateMatch)
        {
            notes.Add(anyDate ? "different date in title" : "date not in title");
        }

        if (!showMatch)
        {
            notes.Add("title doesn't mention the show");
        }

        if (bad != null)
        {
            notes.Add($"title says \"{bad}\"");
        }

        r.Score = score;
        r.Viable = dateMatch && showMatch && bad == null && (r.DurationSeconds <= 0 || minutes >= minMinutes);
        r.Note = string.Join(", ", notes);
    }

    /// <summary>
    /// Scores a result and decides whether it looks like the full event.
    /// </summary>
    /// <param name="r">Result.</param>
    /// <param name="eventName">Event name.</param>
    /// <param name="minMinutes">Minimum length in minutes.</param>
    internal static void Rate(VideoResult r, string eventName, int minMinutes)
    {
        var title = r.Title.ToLowerInvariant();
        var tokens = Regex.Matches(eventName.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).Where(t => t.Length > 1).Distinct().ToList();
        var year = Regex.Match(eventName, @"\b(19|20)\d{2}\b").Value;

        var matched = tokens.Count == 0 ? 0 : tokens.Count(t => title.Contains(t, StringComparison.Ordinal));
        var score = tokens.Count == 0 ? 0 : (int)(50.0 * matched / tokens.Count);

        if (!string.IsNullOrEmpty(year))
        {
            if (title.Contains(year, StringComparison.Ordinal))
            {
                score += 15;
            }
            else if (Regex.IsMatch(title, @"\b(19|20)\d{2}\b"))
            {
                score -= 30; // a different year's event
            }
        }

        if (GoodWords.Any(w => title.Contains(w, StringComparison.Ordinal)))
        {
            score += 20;
        }

        var bad = BadWords.FirstOrDefault(w => Regex.IsMatch(title, @"\b" + Regex.Escape(w) + @"\b"));
        if (bad != null)
        {
            score -= 25;
        }

        var minutes = r.DurationSeconds / 60.0;
        if (minutes >= 120)
        {
            score += 20;
        }
        else if (minutes >= minMinutes)
        {
            score += 10;
        }

        r.Score = score;

        var notes = new List<string>();
        if (r.DurationSeconds <= 0)
        {
            notes.Add("length unknown");
        }
        else if (minutes < minMinutes)
        {
            notes.Add($"only {Math.Round(minutes)} min");
        }

        if (bad != null)
        {
            notes.Add($"title says \"{bad}\"");
        }

        if (tokens.Count > 0 && matched * 2 < tokens.Count)
        {
            notes.Add("title doesn't match the event well");
        }

        // Unknown length is allowed through (Archive items sometimes lack it); short or highlight videos are not.
        r.Viable = (r.DurationSeconds <= 0 || minutes >= minMinutes) && bad == null && (tokens.Count == 0 || matched * 2 >= tokens.Count);
        r.Note = string.Join(", ", notes);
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
            var (_, output) = await YtDlpLocator.RunAsync(
                exe,
                YtDlpLocator.CommonArgs().Concat(new[] { "--flat-playlist", "--dump-json", "--no-warnings", "--ignore-errors", $"ytsearch{n}:{q}" }),
                null,
                ct).ConfigureAwait(false);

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
                    if (string.IsNullOrEmpty(id))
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

    private static async Task<List<VideoResult>> SearchArchiveAsync(string archiveQuery, int n, CancellationToken ct)
    {
        var q = $"({archiveQuery}) AND mediatype:(movies)";
        var url = "https://archive.org/advancedsearch.php?q=" + Uri.EscapeDataString(q)
                  + "&fl[]=identifier&fl[]=title&fl[]=creator&rows=" + n.ToString(CultureInfo.InvariantCulture) + "&output=json";

        using var stream = await Http.Client.GetStreamAsync(url, ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var results = new List<VideoResult>();
        foreach (var d in doc.RootElement.GetProperty("response").GetProperty("docs").EnumerateArray())
        {
            var id = Str(d, "identifier");
            results.Add(new VideoResult
            {
                Source = "Internet Archive",
                Title = Str(d, "title"),
                Url = "https://archive.org/details/" + id,
                Uploader = Str(d, "creator"),
                Thumbnail = "https://archive.org/services/img/" + id
            });
        }

        // The search API doesn't give lengths, so look each item up (in parallel).
        await Task.WhenAll(results.Select(r => FillArchiveDurationAsync(r, ct))).ConfigureAwait(false);
        return results;
    }

    private static async Task FillArchiveDurationAsync(VideoResult r, CancellationToken ct)
    {
        try
        {
            var id = r.Url[(r.Url.LastIndexOf('/') + 1)..];
            using var stream = await Http.Client.GetStreamAsync("https://archive.org/metadata/" + id + "/files", ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            double longest = 0;
            foreach (var f in doc.RootElement.GetProperty("result").EnumerateArray())
            {
                if (f.TryGetProperty("length", out var len))
                {
                    longest = Math.Max(longest, ParseLength(len.ValueKind == JsonValueKind.String ? len.GetString() : len.GetRawText()));
                }
            }

            r.DurationSeconds = longest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // leave duration unknown
        }
    }

    private async Task<List<VideoResult>> SearchOkRuAsync(IEnumerable<string> queries, int n, CancellationToken ct) =>
        (await OkRuSearch.SearchAsync(_ytDlp, queries, n, ct).ConfigureAwait(false))
            .Select(v => new VideoResult { Source = "OK.ru", Title = v.Title, Url = v.Url, DurationSeconds = v.Duration, Thumbnail = v.Thumbnail, Uploader = v.Uploader })
            .ToList();

    private static async Task<List<VideoResult>> SearchDailymotionAsync(IEnumerable<string> queries, int n, CancellationToken ct)
    {
        var all = new List<VideoResult>();
        foreach (var q in queries)
        {
            all.AddRange(await SearchDailymotionOnceAsync(q, n, ct).ConfigureAwait(false));
        }

        return all;
    }

    private static async Task<List<VideoResult>> SearchDailymotionOnceAsync(string query, int n, CancellationToken ct)
    {
        var url = "https://api.dailymotion.com/videos?fields=id,title,duration,url,owner.screenname,thumbnail_240_url&limit="
                  + n.ToString(CultureInfo.InvariantCulture) + "&search=" + Uri.EscapeDataString(query);
        using var stream = await Http.Client.GetStreamAsync(url, ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var results = new List<VideoResult>();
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

        return results;
    }

    private static double ParseLength(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return 0;
        }

        s = s.Trim('"');
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
        {
            return secs;
        }

        // "01:23:45" or "23:45"
        var parts = s.Split(':');
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                return 0;
            }

            total = (total * 60) + v;
        }

        return total;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? string.Empty,
                JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => x.ToString())),
                JsonValueKind.Null => string.Empty,
                _ => v.ToString()
            }
            : string.Empty;

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
