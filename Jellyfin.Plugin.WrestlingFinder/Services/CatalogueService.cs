using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// The built-in catalogue of dated shows and PPVs (from the Wrestling Chronology app):
/// WWF/WWE, WCW, ECW and TNA, each with direct links to the full video.
/// </summary>
public class CatalogueService
{
    private static readonly string[] PromotionWords = { "wwe", "wwf", "wcw", "ecw", "tna", "nwa", "jcp" };
    private static readonly string[] EventShows = { "ppv", "clash of the champions", "weekly ppv" };

    private readonly ILogger<CatalogueService> _logger;
    private readonly Lazy<List<CatalogueEntry>> _entries;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogueService"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public CatalogueService(ILogger<CatalogueService> logger)
    {
        _logger = logger;
        _entries = new Lazy<List<CatalogueEntry>>(Load);
    }

    private static bool Enabled => Plugin.Instance?.Configuration.UseCatalogue ?? true;

    /// <summary>
    /// Finds catalogue videos for one episode of a show.
    /// </summary>
    /// <param name="show">Show name, e.g. "WWE Raw" or "WCW Monday Nitro".</param>
    /// <param name="date">Air date.</param>
    /// <returns>Matching videos, best first.</returns>
    public List<VideoResult> FindEpisode(string show, DateTime date)
    {
        if (!Enabled)
        {
            return new List<VideoResult>();
        }

        return MatchShow(show)
            .Where(e => e.Date == date)
            .SelectMany(ToResults)
            .OrderByDescending(r => r.Score)
            .ToList();
    }

    /// <summary>
    /// Gets the dates the catalogue has for a show between two dates.
    /// </summary>
    /// <param name="show">Show name.</param>
    /// <param name="from">First date.</param>
    /// <param name="to">Last date.</param>
    /// <returns>Episodes (date and title).</returns>
    public List<GuideEpisode> EpisodeDates(string show, DateTime from, DateTime to)
    {
        if (!Enabled)
        {
            return new List<GuideEpisode>();
        }

        return MatchShow(show)
            .Where(e => e.Date >= from && e.Date <= to)
            .GroupBy(e => e.Date)
            .Select(g => new GuideEpisode { Date = g.Key, Title = g.First().Title == g.First().Show ? string.Empty : g.First().Title })
            .OrderBy(e => e.Date)
            .ToList();
    }

    /// <summary>
    /// Finds catalogue videos for a PPV / special event.
    /// </summary>
    /// <param name="eventName">Event name, e.g. "WWF WrestleMania XI" or "WCW Starrcade 1997".</param>
    /// <returns>Matching videos, best first.</returns>
    public List<VideoResult> FindEvent(string eventName)
    {
        if (!Enabled)
        {
            return new List<VideoResult>();
        }

        var promo = PromotionOf(eventName);
        var yearMatch = Regex.Match(eventName, @"\b(19|20)\d{2}\b");
        int? year = yearMatch.Success ? int.Parse(yearMatch.Value, CultureInfo.InvariantCulture) : null;
        var wanted = Tokens(eventName).Where(t => !Regex.IsMatch(t, @"^(19|20)\d{2}$")).ToHashSet();
        if (wanted.Count == 0)
        {
            return new List<VideoResult>();
        }

        var results = new List<VideoResult>();
        foreach (var e in _entries.Value)
        {
            if (!IsEventShow(e.Show) || (promo != null && promo != e.Promotion))
            {
                continue;
            }

            // Titles like "Starrcade '97" carry the year as two digits.
            var titleTokens = Tokens(Regex.Replace(e.Title, @"'(\d{2})\b", m => " " + (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) > 50 ? "19" : "20") + m.Groups[1].Value))
                .Where(t => !Regex.IsMatch(t, @"^(19|20)\d{2}$")).ToHashSet();
            if (titleTokens.Count == 0)
            {
                continue;
            }

            var exact = titleTokens.SetEquals(wanted);
            var titleHasYear = Regex.IsMatch(e.Title, @"\b(19|20)\d{2}\b|'\d{2}\b");
            var contains = wanted.IsSubsetOf(titleTokens)
                           || (titleTokens.IsSubsetOf(wanted) && (year != null || !titleHasYear)); // "WrestleMania 2000" isn't "WrestleMania XI"
            if (!contains)
            {
                continue;
            }

            if (year != null && e.Date.Year != year)
            {
                continue;
            }

            foreach (var r in ToResults(e))
            {
                r.Score += exact ? 50 : 0;
                results.Add(r);
            }
        }

        // If a name like "In Your House" matches many events, keep the list manageable.
        return results.OrderByDescending(r => r.Score).ThenBy(r => r.CatalogueDate, StringComparer.Ordinal).Take(40).ToList();
    }

    private IEnumerable<CatalogueEntry> MatchShow(string show)
    {
        var promo = PromotionOf(show);
        var wanted = Tokens(show).ToHashSet();
        if (wanted.Count == 0)
        {
            return Enumerable.Empty<CatalogueEntry>();
        }

        // Find the catalogue show whose name best fits: all its words must be in what was asked for.
        var candidates = _entries.Value
            .Where(e => !e.Show.Equals("PPV", StringComparison.OrdinalIgnoreCase) && (promo == null || promo == e.Promotion))
            .Select(e => (e.Promotion, e.Show))
            .Distinct()
            .Select(s => (s.Promotion, s.Show, Words: Tokens(s.Show).ToHashSet()))
            .Where(s => s.Words.Count > 0 && s.Words.IsSubsetOf(wanted))
            .OrderByDescending(s => s.Words.SetEquals(wanted))
            .ThenByDescending(s => s.Words.Count)
            .ToList();
        if (candidates.Count == 0)
        {
            return Enumerable.Empty<CatalogueEntry>();
        }

        var best = candidates[0];
        return _entries.Value.Where(e => e.Promotion == best.Promotion && e.Show == best.Show);
    }

    private static IEnumerable<VideoResult> ToResults(CatalogueEntry e)
    {
        var date = e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var name = IsEventShow(e.Show) ? e.Title : PromoName(e.Promotion, e.Date) + " " + e.Show;
        foreach (var s in e.Sources)
        {
            var multiPart = s.Parts > 1;
            yield return new VideoResult
            {
                Source = "Catalogue · " + (string.IsNullOrEmpty(s.Label) ? s.Type : s.Label),
                Title = $"{name} ({date})",
                Url = s.Url,
                Uploader = "Wrestling Chronology catalogue",
                Thumbnail = s.Type == "youtube" && s.Url.Contains("v=", StringComparison.Ordinal)
                    ? "https://i.ytimg.com/vi/" + s.Url[(s.Url.IndexOf("v=", StringComparison.Ordinal) + 2)..] + "/mqdefault.jpg"
                    : e.Thumbnail,
                DurationSeconds = s.Duration > 0 ? s.Duration : e.Duration,
                Score = 200 + (s.Official ? 30 : 0) + Math.Min(s.Height, 1080) / 20 - (multiPart ? 300 : 0),
                Viable = !multiPart,
                Note = multiPart ? $"split into {s.Parts} parts on Dailymotion; only part 1 would download" : string.Empty,
                FromCatalogue = true,
                CatalogueDate = date
            };
        }
    }

    private static bool IsEventShow(string show) => EventShows.Contains(show.ToLowerInvariant());

    private static string PromoName(string promotion, DateTime date) => promotion switch
    {
        "wwe" => date < new DateTime(2002, 5, 6) ? "WWF" : "WWE",
        _ => promotion.ToUpperInvariant()
    };

    /// <summary>
    /// Which catalogue pack a name belongs to, from its promotion word (null if none).
    /// </summary>
    private static string? PromotionOf(string name)
    {
        var words = Regex.Matches(name.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).ToList();
        if (words.Contains("wwe") || words.Contains("wwf"))
        {
            return "wwe";
        }

        if (words.Contains("wcw") || words.Contains("jcp"))
        {
            return "wcw";
        }

        if (words.Contains("ecw"))
        {
            return "ecw";
        }

        if (words.Contains("tna") || words.Contains("impact"))
        {
            return "tna";
        }

        return null;
    }

    /// <summary>
    /// Lower-case words, without promotion names, weekday prefixes or filler.
    /// </summary>
    private static IEnumerable<string> Tokens(string s) =>
        Regex.Matches(s.ToLowerInvariant().Replace("'s", string.Empty, StringComparison.Ordinal), "[a-z0-9]+").Select(m => m.Value)
            .Where(t => !PromotionWords.Contains(t) && t is not ("the" or "monday" or "tuesday" or "wednesday" or "thursday" or "friday" or "sunday" or "nwa" or "of" or "a" or "and" or "night"))
            .Select(t => t == "iwh" ? "impact" : RomanToNumber(t))
            .Distinct();

    /// <summary>
    /// "xi" becomes "11", so "WrestleMania XI" and "Clash of the Champions 11" match the same way.
    /// </summary>
    private static string RomanToNumber(string t)
    {
        if (t.Length == 0 || t.Length > 7 || !Regex.IsMatch(t, "^m{0,3}(cm|cd|d?c{0,3})(xc|xl|l?x{0,3})(ix|iv|v?i{0,3})$"))
        {
            return t;
        }

        var values = new Dictionary<char, int> { ['i'] = 1, ['v'] = 5, ['x'] = 10, ['l'] = 50, ['c'] = 100, ['d'] = 500, ['m'] = 1000 };
        var total = 0;
        for (var i = 0; i < t.Length; i++)
        {
            var v = values[t[i]];
            total += i + 1 < t.Length && values[t[i + 1]] > v ? -v : v;
        }

        // Only small numerals; "mix", "civil" etc. aren't numerals, but "mcm" style years aren't used in titles either.
        return total is > 0 and <= 100 ? total.ToString(CultureInfo.InvariantCulture) : t;
    }

    private List<CatalogueEntry> Load()
    {
        var list = new List<CatalogueEntry>();
        var asm = typeof(CatalogueService).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.Contains(".Catalogue.", StringComparison.Ordinal) && n.EndsWith(".json.gz", StringComparison.Ordinal)))
        {
            try
            {
                using var raw = asm.GetManifestResourceStream(name)!;
                using var gz = new GZipStream(raw, CompressionMode.Decompress);
                using var doc = JsonDocument.Parse(gz);
                var promo = doc.RootElement.GetProperty("promotion").GetString() ?? string.Empty;
                foreach (var e in doc.RootElement.GetProperty("episodes").EnumerateArray())
                {
                    if (!DateTime.TryParseExact(e.GetProperty("date").GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        continue;
                    }

                    var entry = new CatalogueEntry
                    {
                        Promotion = promo,
                        Date = date,
                        Show = e.GetProperty("show").GetString() ?? string.Empty,
                        Title = e.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                        Duration = e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0,
                        Thumbnail = e.TryGetProperty("thumb", out var th) ? th.GetString() ?? string.Empty : string.Empty
                    };
                    foreach (var s in e.GetProperty("sources").EnumerateArray())
                    {
                        entry.Sources.Add(new CatalogueSource
                        {
                            Type = s.GetProperty("type").GetString() ?? string.Empty,
                            Url = s.GetProperty("url").GetString() ?? string.Empty,
                            Label = s.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty,
                            Duration = s.TryGetProperty("duration", out var sd) && sd.ValueKind == JsonValueKind.Number ? sd.GetDouble() : 0,
                            Height = s.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : 0,
                            Parts = s.TryGetProperty("parts", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 1,
                            Official = s.TryGetProperty("official", out var o) && o.ValueKind == JsonValueKind.True
                        });
                    }

                    list.Add(entry);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException or IOException)
            {
                _logger.LogError(ex, "Could not load catalogue {Name}", name);
            }
        }

        _logger.LogInformation("Wrestling catalogue loaded: {Count} shows and events", list.Count);
        return list;
    }

    private sealed class CatalogueEntry
    {
        public string Promotion { get; set; } = string.Empty;

        public DateTime Date { get; set; }

        public string Show { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public double Duration { get; set; }

        public string Thumbnail { get; set; } = string.Empty;

        public List<CatalogueSource> Sources { get; } = new();
    }

    private sealed class CatalogueSource
    {
        public string Type { get; set; } = string.Empty;

        public string Url { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;

        public double Duration { get; set; }

        public int Height { get; set; }

        public int Parts { get; set; } = 1;

        public bool Official { get; set; }
    }
}
