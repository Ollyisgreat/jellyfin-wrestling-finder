using System;
using System.Collections.Concurrent;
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
/// "Scan for new videos": goes through the Wrestling Chronology app's source list (Internet Archive collections and
/// official YouTube playlists), finds uploads the catalogue doesn't have yet, works out their date and show, and adds them.
/// Only runs when you press the button; can be paused, resumed and cancelled.
/// </summary>
public class CatalogueScanner
{
    private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".avi", ".mpg", ".mpeg", ".webm", ".ogv", ".m4v", ".ts", ".wmv", ".flv", ".mov" };
    private static readonly string[] EventShows = { "PPV", "Clash of the Champions" };

    private static readonly (string Promotion, string Pattern, string Show)[] ShowWords =
    {
        ("wwe", @"\bsmack ?down\b", "SmackDown"),
        ("wwe", @"\braw\b", "Raw"),
        ("wwe", @"\bheat\b", "Heat"),
        ("wcw", @"\bnitro\b", "Nitro"),
        ("wcw", @"\bthunder\b", "Thunder"),
        ("wcw", @"\bclash of (the )?champions\b", "Clash of the Champions"),
        ("wcw", @"\bsaturday night\b", "Saturday Night"),
        ("wcw", @"\bworld ?wide\b", "Worldwide"),
        ("wcw", @"\bpower ?hour\b", "Power Hour"),
        ("wcw", @"\bmain event\b", "Main Event"),
        ("wcw", @"\bprime\b", "Prime"),
        ("wcw", @"\bpro( wrestling)?\b", "Pro"),
        ("ecw", @"\bhardcore tv\b", "Hardcore TV"),
        ("ecw", @"\btnn\b", "ECW on TNN"),
        ("tna", @"\bweekly ppv\b", "Weekly PPV"),
        ("tna", @"\bimpact\b", "Impact")
    };

    private readonly ILogger<CatalogueScanner> _logger;
    private readonly CatalogueService _catalogue;
    private readonly YtDlpLocator _ytDlp;
    private readonly object _lock = new();
    private ScanStatus _status = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _paused;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogueScanner"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="catalogue">Catalogue.</param>
    /// <param name="ytDlp">yt-dlp (for YouTube playlists).</param>
    public CatalogueScanner(ILogger<CatalogueScanner> logger, CatalogueService catalogue, YtDlpLocator ytDlp)
    {
        _logger = logger;
        _catalogue = catalogue;
        _ytDlp = ytDlp;
    }

    /// <summary>
    /// Gets a snapshot of the scan's progress and the catalogue's size.
    /// </summary>
    /// <returns>Status.</returns>
    public ScanStatus Status()
    {
        var (shows, videos, found) = _catalogue.Counts;
        lock (_lock)
        {
            return new ScanStatus
            {
                State = _status.State,
                Total = _status.Total,
                Done = _status.Done,
                Found = _status.Found,
                Undated = _status.Undated,
                Failed = _status.Failed,
                Current = _status.Current,
                Started = _status.Started,
                Ended = _status.Ended,
                Recent = _status.Recent.Take(25).ToList(),
                CatalogueShows = shows,
                CatalogueVideos = videos,
                CatalogueFound = found
            };
        }
    }

    /// <summary>
    /// Starts a scan (does nothing if one is already running or paused).
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_status.State is "Scanning" or "Paused")
            {
                return;
            }

            var sources = _catalogue.ScanSources();
            _cts = new CancellationTokenSource();
            _paused = null;
            _status = new ScanStatus { State = "Scanning", Total = sources.Count, Started = DateTime.UtcNow };
            var token = _cts.Token;
            _ = Task.Run(() => RunAsync(sources, token));
        }
    }

    /// <summary>
    /// Pauses the scan after the places it's checking right now.
    /// </summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (_status.State == "Scanning")
            {
                _paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _status.State = "Paused";
            }
        }
    }

    /// <summary>
    /// Carries on a paused scan.
    /// </summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (_status.State == "Paused")
            {
                _status.State = "Scanning";
                _paused?.TrySetResult(true);
                _paused = null;
            }
        }
    }

    /// <summary>
    /// Stops the scan. Videos found so far are kept.
    /// </summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_status.State is "Scanning" or "Paused")
            {
                _status.State = "Cancelled";
                _cts?.Cancel();
                _paused?.TrySetResult(true);
                _paused = null;
            }
        }
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task? wait;
        lock (_lock)
        {
            wait = _paused?.Task;
        }

        if (wait != null)
        {
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(List<ScanSource> sources, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<ScanSource>(sources.OrderBy(s => s.Kind == "youtube")); // archive first, then YouTube
        var pending = new List<FoundVideo>();

        async Task Flush()
        {
            List<FoundVideo> batch;
            lock (pending)
            {
                batch = pending.ToList();
                pending.Clear();
            }

            if (batch.Count > 0)
            {
                await Task.Run(() => _catalogue.AddFound(batch)).ConfigureAwait(false);
            }
        }

        async Task Worker()
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !queue.TryDequeue(out var source))
                {
                    return;
                }

                SetCurrent(source.Name.Length > 0 ? source.Name : source.Id);
                try
                {
                    var found = source.Kind == "youtube"
                        ? await ScanYouTubeAsync(source, ct).ConfigureAwait(false)
                        : await ScanArchiveAsync(source, ct).ConfigureAwait(false);
                    lock (pending)
                    {
                        pending.AddRange(found);
                    }

                    lock (_lock)
                    {
                        _status.Found += found.Count;
                        _status.Recent.InsertRange(0, found.OrderByDescending(f => f.Date, StringComparer.Ordinal));
                        if (_status.Recent.Count > 50)
                        {
                            _status.Recent.RemoveRange(50, _status.Recent.Count - 50);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Catalogue scan: couldn't check {Source}", source.Id);
                    lock (_lock)
                    {
                        _status.Failed++;
                    }
                }

                lock (_lock)
                {
                    _status.Done++;
                }

                if (pending.Count >= 20)
                {
                    await Flush().ConfigureAwait(false);
                }

                // Be gentle with the sites.
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }

        try
        {
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Worker())).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Catalogue scan failed");
        }

        await Flush().ConfigureAwait(false);
        lock (_lock)
        {
            if (_status.State == "Scanning")
            {
                _status.State = "Finished";
            }

            _status.Current = string.Empty;
            _status.Ended = DateTime.UtcNow;
        }

        _logger.LogInformation("Catalogue scan {State}: {Found} new videos", _status.State, _status.Found);
    }

    private void SetCurrent(string what)
    {
        lock (_lock)
        {
            _status.Current = what;
        }
    }

    private void CountUndated()
    {
        lock (_lock)
        {
            _status.Undated++;
        }
    }

    // ---------------- Internet Archive ----------------
    private async Task<List<FoundVideo>> ScanArchiveAsync(ScanSource source, CancellationToken ct)
    {
        var found = new List<FoundVideo>();
        using var stream = await Http.Client.GetStreamAsync("https://archive.org/metadata/" + Uri.EscapeDataString(source.Id) + "/files", ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("result", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return found;
        }

        var all = files.EnumerateArray()
            .Select(f => (Name: Str(f, "name"), Origin: Str(f, "source"), Length: Str(f, "length"), Height: Str(f, "height")))
            .Where(f => VideoExtensions.Any(e => f.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Prefer the uploaded originals; fall back to archive.org's own copies if there are none.
        var videos = all.Where(f => f.Origin == "original").ToList();
        if (videos.Count == 0)
        {
            videos = all;
        }

        var isEvents = EventShows.Contains(source.Show, StringComparer.OrdinalIgnoreCase);
        var collectionYear = source.Year ?? FileNameDates.YearHint(source.Name, source.Id);

        foreach (var f in videos)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Known.Contains(f.Name))
            {
                continue;
            }

            var url = "https://archive.org/download/" + Uri.EscapeDataString(source.Id) + "/" + string.Join('/', f.Name.Split('/').Select(Uri.EscapeDataString));
            if (_catalogue.HasUrl(url))
            {
                continue;
            }

            var seconds = ParseLength(f.Length);
            if (seconds > 0 && seconds < 15 * 60)
            {
                continue; // a clip or promo, not a show
            }

            int.TryParse(f.Height, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height);
            var video = new FoundVideo
            {
                Promotion = source.Promotion,
                Type = "archive",
                Url = url,
                Label = "Internet Archive" + (height > 0 ? " · " + height + "p" : string.Empty),
                Duration = seconds,
                Height = height,
                Thumbnail = "https://archive.org/services/img/" + Uri.EscapeDataString(source.Id),
                FoundIn = source.Name.Length > 0 ? source.Name : source.Id
            };

            if (isEvents ? DateEvent(video, f.Name, source.Order, collectionYear, source.Show) : DateEpisode(video, f.Name, source, collectionYear))
            {
                found.Add(video);
            }
            else
            {
                CountUndated();
            }
        }

        return found;
    }

    /// <summary>
    /// Works out which PPV a file is: a full date in the name wins, otherwise the event name is matched against the catalogue.
    /// </summary>
    private bool DateEvent(FoundVideo v, string name, string order, int? collectionYear, string defaultShow)
    {
        var eventName = FileNameDates.EventName(name);
        var year = FileNameDates.YearHint(eventName) ?? collectionYear;
        var date = FileNameDates.Parse(name, order, null, null);
        if (date != null && (year == null || Math.Abs(date.Value.Year - year.Value) <= 1))
        {
            var known = _catalogue.OnDate(v.Promotion, date.Value, eventsOnly: true);
            v.Date = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            v.Show = known?.Show ?? (defaultShow.Length > 0 ? defaultShow : "PPV");
            v.Title = known?.Title ?? StripPromotion(eventName);
            return v.Title.Length > 0;
        }

        var match = _catalogue.MatchEventName(v.Promotion, eventName, year);
        if (match == null)
        {
            return false;
        }

        v.Date = match.Value.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        v.Show = match.Value.Show;
        v.Title = match.Value.Title;
        return true;
    }

    private bool DateEpisode(FoundVideo v, string name, ScanSource source, int? collectionYear)
    {
        var year = collectionYear ?? FileNameDates.YearHint(name);
        var date = FileNameDates.Parse(name, source.Order, year, FileNameDates.MonthHint(name, source.Name));
        if (date == null)
        {
            return false;
        }

        var show = source.Show.Length > 0 ? source.Show : GuessShow(v.Promotion, name) ?? _catalogue.OnDate(v.Promotion, date.Value, eventsOnly: false)?.Show;
        if (string.IsNullOrEmpty(show))
        {
            return false;
        }

        v.Date = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        v.Show = show;
        v.Title = show;
        return true;
    }

    // ---------------- YouTube ----------------
    private async Task<List<FoundVideo>> ScanYouTubeAsync(ScanSource source, CancellationToken ct)
    {
        var found = new List<FoundVideo>();
        var exe = await _ytDlp.GetAsync(ct).ConfigureAwait(false);
        var args = YtDlpLocator.CommonArgs();
        args.AddRange(new[]
        {
            "--flat-playlist", "--dump-json", "--no-warnings", "--ignore-errors",
            "--playlist-end", Math.Clamp(source.Limit, 1, 2000).ToString(CultureInfo.InvariantCulture),
            "https://www.youtube.com/playlist?list=" + source.Id
        });
        var (_, output) = await YtDlpLocator.RunAsync(exe, args, null, ct).ConfigureAwait(false);

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.TrimStart().StartsWith('{'))
            {
                continue;
            }

            string id, title;
            double duration;
            try
            {
                using var doc = JsonDocument.Parse(line);
                id = Str(doc.RootElement, "id");
                title = Str(doc.RootElement, "title");
                duration = doc.RootElement.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
            }
            catch (JsonException)
            {
                continue;
            }

            if (id.Length == 0 || title.Length == 0)
            {
                continue;
            }

            var url = "https://www.youtube.com/watch?v=" + id;
            if (_catalogue.HasUrl(url) || (duration > 0 && duration < 15 * 60))
            {
                continue;
            }

            // Channel-wide lists: only "FULL EPISODE / FULL EVENT / FULL SHOW" uploads, never single matches.
            var fullShow = Regex.IsMatch(title, @"(?i)\bfull\s+(episode|event|show|ppv|pay[- ]per[- ]view|card)\b");
            if (source.Show.Length == 0 && !fullShow)
            {
                continue;
            }

            if (Regex.IsMatch(title, @"(?i)\bfull match\b"))
            {
                continue;
            }

            var promotion = PromotionIn(title) ?? source.Promotion;
            var video = new FoundVideo
            {
                Promotion = promotion,
                Type = "youtube",
                Url = url,
                Label = "Official YouTube",
                Duration = duration,
                Thumbnail = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg",
                FoundIn = source.Name
            };

            var isEvent = EventShows.Contains(source.Show, StringComparer.OrdinalIgnoreCase)
                          || (source.Show.Length == 0 && Regex.IsMatch(title, @"(?i)\bfull\s+(event|ppv|pay[- ]per[- ]view)\b"));
            var ok = isEvent
                ? DateEvent(video, title, "MDY", null, source.Show)
                : DateYouTubeEpisode(video, title, source);
            if (ok)
            {
                found.Add(video);
            }
            else
            {
                CountUndated();
            }
        }

        return found;
    }

    private bool DateYouTubeEpisode(FoundVideo v, string title, ScanSource source)
    {
        var date = FileNameDates.Parse(title, "MDY", null, null);
        if (date == null)
        {
            return false;
        }

        var show = source.Show.Length > 0 ? source.Show : GuessShow(v.Promotion, title) ?? _catalogue.OnDate(v.Promotion, date.Value, eventsOnly: false)?.Show;
        if (string.IsNullOrEmpty(show))
        {
            return false;
        }

        v.Date = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        v.Show = show;
        v.Title = show;
        return true;
    }

    // ---------------- helpers ----------------
    private static string? GuessShow(string promotion, string text)
    {
        var t = text.ToLowerInvariant().Replace('.', ' ').Replace('_', ' ');
        return ShowWords.Where(s => s.Promotion == promotion).FirstOrDefault(s => Regex.IsMatch(t, s.Pattern)).Show;
    }

    private static string? PromotionIn(string title)
    {
        var t = title.ToLowerInvariant();
        if (Regex.IsMatch(t, @"\bwcw\b|\bnwa\b|\bjcp\b|\bjim crockett\b"))
        {
            return "wcw";
        }

        if (Regex.IsMatch(t, @"\becw\b"))
        {
            return "ecw";
        }

        if (Regex.IsMatch(t, @"\btna\b|\bimpact\b"))
        {
            return "tna";
        }

        if (Regex.IsMatch(t, @"\bwwf\b|\bwwe\b"))
        {
            return "wwe";
        }

        return null;
    }

    private static string StripPromotion(string name) =>
        Regex.Replace(name, @"(?i)^\s*(wwf|wwe|wcw|ecw|tna|nwa|w\s?cw|nwo|/)+\s+", string.Empty).Trim();

    private static double ParseLength(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return 0;
        }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
        {
            return secs;
        }

        double total = 0;
        foreach (var p in s.Split(':'))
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
        e.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : string.Empty) : string.Empty;
}
