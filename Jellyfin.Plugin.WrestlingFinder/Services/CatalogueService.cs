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
    private readonly object _lock = new();
    private List<CatalogueEntry>? _entries;
    private HashSet<string> _urls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogueService"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public CatalogueService(ILogger<CatalogueService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets how many shows and events the catalogue has, and how many of their videos were found by scanning.
    /// </summary>
    public (int Shows, int Videos, int Found) Counts
    {
        get
        {
            var all = Entries;
            return (all.Count, all.Sum(e => e.Sources.Count), all.Sum(e => e.Sources.Count(s => s.Discovered)));
        }
    }

    // Copy-on-write: searches read a snapshot while a scan adds to it.
    private List<CatalogueEntry> Entries
    {
        get
        {
            if (_entries != null)
            {
                return _entries;
            }

            lock (_lock)
            {
                if (_entries == null)
                {
                    var list = Load();
                    MergeDiscovered(list, LoadDiscovered());
                    _urls = list.SelectMany(e => e.Sources).Select(x => NormaliseUrl(x.Url)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    _entries = list;
                }

                return _entries;
            }
        }
    }

    private static string DiscoveredPath => Path.Combine(Plugin.Instance!.DataFolderPath, "catalogue-found.json");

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
        foreach (var e in Entries)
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

    /// <summary>
    /// Gets a value indicating whether this video link is already in the catalogue.
    /// </summary>
    /// <param name="url">Video URL.</param>
    /// <returns>True if known.</returns>
    public bool HasUrl(string url)
    {
        _ = Entries;
        lock (_lock)
        {
            return _urls.Contains(NormaliseUrl(url));
        }
    }

    /// <summary>
    /// Finds the catalogue event a PPV file name refers to, e.g. "WWF In Your House Bad Blood 1997" → Badd Blood (1997-10-05).
    /// Returns null if nothing fits, or if several events fit equally (it doesn't guess).
    /// </summary>
    /// <param name="promotion">Catalogue pack (wwe, wcw, ecw, tna).</param>
    /// <param name="name">Event name from the file name or title.</param>
    /// <param name="year">Year, if known.</param>
    /// <returns>The event's date and title, or null.</returns>
    public (DateTime Date, string Title, string Show)? MatchEventName(string promotion, string name, int? year)
    {
        var wanted = FileNameDates.EventWords(name);
        if (wanted.Count == 0)
        {
            return null;
        }

        var scored = new List<(double Score, CatalogueEntry Entry)>();
        foreach (var e in Entries)
        {
            if (e.Promotion != promotion || !IsEventShow(e.Show) || (year != null && e.Date.Year != year))
            {
                continue;
            }

            var words = FileNameDates.EventWords(e.Title);
            if (words.Count == 0)
            {
                continue;
            }

            var common = words.Intersect(wanted).Count();
            double ofTitle = (double)common / words.Count, ofName = (double)common / wanted.Count;
            if (ofTitle >= 0.6 && ofName >= 0.5)
            {
                scored.Add((ofTitle + ofName, e));
            }
        }

        if (scored.Count == 0)
        {
            return null;
        }

        var top = scored.Max(x => x.Score);
        var best = scored.Where(x => Math.Abs(x.Score - top) < 1e-9).Select(x => x.Entry).ToList();
        if (best.Select(e => e.Date).Distinct().Count() > 1)
        {
            return null;
        }

        return (best[0].Date, best[0].Title, best[0].Show);
    }

    /// <summary>
    /// Gets what the catalogue has on a date for a promotion (to name a new video found for that date).
    /// </summary>
    /// <param name="promotion">Catalogue pack.</param>
    /// <param name="date">Date.</param>
    /// <param name="eventsOnly">Only PPVs / specials.</param>
    /// <returns>The show and title, or null.</returns>
    public (string Show, string Title)? OnDate(string promotion, DateTime date, bool eventsOnly)
    {
        var e = Entries.FirstOrDefault(x => x.Promotion == promotion && x.Date == date && (!eventsOnly || IsEventShow(x.Show)));
        return e == null ? null : (e.Show, e.Title);
    }

    /// <summary>
    /// Adds videos found by a scan and saves them, so they're kept after a restart.
    /// </summary>
    /// <param name="found">New videos.</param>
    public void AddFound(IReadOnlyCollection<FoundVideo> found)
    {
        if (found.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            var current = Entries;
            var copy = current.Select(e => e.Clone()).ToList();
            var added = MergeDiscovered(copy, found);
            var all = LoadDiscovered();
            all.AddRange(added);
            SaveDiscovered(all);
            foreach (var f in added)
            {
                _urls.Add(NormaliseUrl(f.Url));
            }

            _entries = copy;
        }
    }

    /// <summary>
    /// Forgets every video found by scanning (the built-in catalogue stays).
    /// </summary>
    public void ClearFound()
    {
        lock (_lock)
        {
            try
            {
                File.Delete(DiscoveredPath);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Could not delete {Path}", DiscoveredPath);
            }

            _entries = null;
        }
    }

    /// <summary>
    /// Gets the app's list of places to scan (Internet Archive collections and official YouTube playlists).
    /// </summary>
    /// <returns>Sources.</returns>
    public List<ScanSource> ScanSources()
    {
        var list = new List<ScanSource>();
        var asm = typeof(CatalogueService).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Catalogue.sources.json.gz", StringComparison.Ordinal));
        if (name == null)
        {
            return list;
        }

        using var raw = asm.GetManifestResourceStream(name)!;
        using var gz = new GZipStream(raw, CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(gz);
        foreach (var s in doc.RootElement.GetProperty("sources").EnumerateArray())
        {
            list.Add(new ScanSource
            {
                Kind = Str(s, "kind"),
                Promotion = Str(s, "promotion"),
                Id = Str(s, "id"),
                Name = Str(s, "name"),
                Show = Str(s, "show"),
                Order = Str(s, "order"),
                Year = s.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : null,
                Limit = s.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 150,
                Known = s.TryGetProperty("known", out var k) ? k.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal) : new HashSet<string>()
            });
        }

        return list;
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    /// <summary>
    /// Adds found videos to the entry for their show and date (making one if needed); returns the ones actually added.
    /// </summary>
    private static List<FoundVideo> MergeDiscovered(List<CatalogueEntry> entries, IEnumerable<FoundVideo> found)
    {
        var added = new List<FoundVideo>();
        var urls = entries.SelectMany(e => e.Sources).Select(x => NormaliseUrl(x.Url)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in found)
        {
            if (!DateTime.TryParseExact(f.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || !urls.Add(NormaliseUrl(f.Url)))
            {
                continue;
            }

            var entry = entries.FirstOrDefault(e => e.Promotion == f.Promotion && e.Date == date && string.Equals(e.Show, f.Show, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = new CatalogueEntry { Promotion = f.Promotion, Date = date, Show = f.Show, Title = f.Title, Duration = f.Duration, Thumbnail = f.Thumbnail };
                entries.Add(entry);
            }

            entry.Sources.Add(new CatalogueSource { Type = f.Type, Url = f.Url, Label = f.Label, Duration = f.Duration, Height = f.Height, Discovered = true });
            added.Add(f);
        }

        return added;
    }

    private List<FoundVideo> LoadDiscovered()
    {
        try
        {
            if (Plugin.Instance != null && File.Exists(DiscoveredPath))
            {
                return JsonSerializer.Deserialize<List<FoundVideo>>(File.ReadAllText(DiscoveredPath)) ?? new List<FoundVideo>();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "Could not read {Path}", DiscoveredPath);
        }

        return new List<FoundVideo>();
    }

    private void SaveDiscovered(List<FoundVideo> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DiscoveredPath)!);
            var tmp = DiscoveredPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all));
            File.Move(tmp, DiscoveredPath, true);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Could not save {Path}", DiscoveredPath);
        }
    }

    private static string NormaliseUrl(string url) =>
        Uri.UnescapeDataString(url).Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
           .Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase).TrimEnd('/');

    private IEnumerable<CatalogueEntry> MatchShow(string show)
    {
        var promo = PromotionOf(show);
        var wanted = Tokens(show).ToHashSet();
        if (wanted.Count == 0)
        {
            return Enumerable.Empty<CatalogueEntry>();
        }

        // Find the catalogue show whose name best fits: all its words must be in what was asked for.
        var candidates = Entries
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
        return Entries.Where(e => e.Promotion == best.Promotion && e.Show == best.Show);
    }

    private static IEnumerable<VideoResult> ToResults(CatalogueEntry e)
    {
        var date = e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var name = IsEventShow(e.Show) ? e.Title : PromoName(e.Promotion, e.Date) + " " + e.Show;
        foreach (var s in e.Sources)
        {
            var multiPart = s.Parts > 1;
            var scoreAdjust = s.Discovered ? -20 : 0;
            yield return new VideoResult
            {
                Source = "Catalogue · " + (string.IsNullOrEmpty(s.Label) ? s.Type : s.Label),
                Title = $"{name} ({date})",
                Url = s.Url,
                Uploader = s.Discovered ? "Found by catalogue scan" : "Wrestling Chronology catalogue",
                Thumbnail = s.Type == "youtube" && s.Url.Contains("v=", StringComparison.Ordinal)
                    ? "https://i.ytimg.com/vi/" + s.Url[(s.Url.IndexOf("v=", StringComparison.Ordinal) + 2)..] + "/mqdefault.jpg"
                    : e.Thumbnail,
                DurationSeconds = s.Duration > 0 ? s.Duration : e.Duration,
                Score = 200 + scoreAdjust + (s.Official ? 30 : 0) + Math.Min(s.Height, 1080) / 20 - (multiPart ? 300 : 0),
                Viable = !multiPart,
                Note = multiPart ? $"split into {s.Parts} parts on Dailymotion; only part 1 would download"
                    : s.Discovered ? "found by scan; date read from the file name, so check it" : string.Empty,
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
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.Contains(".Catalogue.", StringComparison.Ordinal) && n.EndsWith(".json.gz", StringComparison.Ordinal) && !n.EndsWith(".sources.json.gz", StringComparison.Ordinal)))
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

        public CatalogueEntry Clone()
        {
            var c = new CatalogueEntry { Promotion = Promotion, Date = Date, Show = Show, Title = Title, Duration = Duration, Thumbnail = Thumbnail };
            c.Sources.AddRange(Sources);
            return c;
        }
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

        public bool Discovered { get; set; }
    }
}
