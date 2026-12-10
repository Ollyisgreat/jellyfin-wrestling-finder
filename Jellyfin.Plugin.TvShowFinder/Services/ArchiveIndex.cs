using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Internet Archive uploads of a show. Classic shows are usually uploaded as one item holding many episode files,
/// so this looks inside each upload and lists its video files. Cached per show, so a season or series search reuses it.
/// </summary>
public class ArchiveIndex
{
    private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".avi", ".mpg", ".mpeg", ".webm", ".ogv", ".m4v", ".wmv", ".flv", ".mov", ".ts" };

    private readonly ConcurrentDictionary<int, (DateTime Fetched, List<ArchiveFile> Files)> _cache = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();
    private readonly ILogger<ArchiveIndex> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveIndex"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public ArchiveIndex(ILogger<ArchiveIndex> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets every video file in the show's Internet Archive uploads (cached for 2 hours).
    /// </summary>
    /// <param name="show">Show.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Files.</returns>
    public async Task<List<ArchiveFile>> GetFilesAsync(ShowInfo show, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(show.Id, out var c) && DateTime.UtcNow - c.Fetched < TimeSpan.FromHours(2))
        {
            return c.Files;
        }

        var gate = _locks.GetOrAdd(show.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(show.Id, out c) && DateTime.UtcNow - c.Fetched < TimeSpan.FromHours(2))
            {
                return c.Files;
            }

            var files = await BuildAsync(show, cancellationToken).ConfigureAwait(false);
            _cache[show.Id] = (DateTime.UtcNow, files);
            return files;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<ArchiveFile>> BuildAsync(ShowInfo show, CancellationToken ct)
    {
        var rows = Math.Clamp(Plugin.Instance?.Configuration.ArchiveItemsToCheck ?? 15, 1, 50);
        var q = $"\"{show.Name.Replace("\"", string.Empty, StringComparison.Ordinal)}\" AND mediatype:(movies)";
        var url = "https://archive.org/advancedsearch.php?q=" + Uri.EscapeDataString(q)
                  + "&fl[]=identifier&fl[]=title&fl[]=creator&sort[]=downloads+desc&rows=" + rows.ToString(CultureInfo.InvariantCulture) + "&output=json";

        var items = new List<(string Id, string Title, string Creator)>();
        using (var stream = await Http.Client.GetStreamAsync(url, ct).ConfigureAwait(false))
        using (var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false))
        {
            foreach (var d in doc.RootElement.GetProperty("response").GetProperty("docs").EnumerateArray())
            {
                items.Add((Str(d, "identifier"), Str(d, "title"), Str(d, "creator")));
            }
        }

        var all = new ConcurrentBag<ArchiveFile>();
        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(items.Where(i => i.Id.Length > 0).Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var f in await ListFilesAsync(item.Id, item.Title, item.Creator, ct).ConfigureAwait(false))
                {
                    all.Add(f);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Couldn't read Internet Archive item {Id}", item.Id);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        return all.ToList();
    }

    private static async Task<List<ArchiveFile>> ListFilesAsync(string id, string title, string creator, CancellationToken ct)
    {
        using var stream = await Http.Client.GetStreamAsync("https://archive.org/metadata/" + Uri.EscapeDataString(id) + "/files", ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("result", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return new List<ArchiveFile>();
        }

        var videos = files.EnumerateArray()
            .Select(f => new ArchiveFile
            {
                ItemId = id,
                ItemTitle = title,
                Creator = creator,
                Name = Str(f, "name"),
                Original = Str(f, "source") == "original",
                Seconds = ParseLength(Str(f, "length")),
                Height = int.TryParse(Str(f, "height"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : 0
            })
            .Where(f => VideoExtensions.Any(e => f.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Keep the uploaded originals; archive.org's own re-encodes only if there are no originals.
        var originals = videos.Where(v => v.Original).ToList();
        var chosen = originals.Count > 0 ? originals : videos;

        // Skip tiny files (logos, samples).
        return chosen.Where(v => v.Seconds <= 0 || v.Seconds >= 180).ToList();
    }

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
        e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? string.Empty,
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => x.ToString())),
                _ => string.Empty
            }
            : string.Empty;
}

/// <summary>
/// A video file inside an Internet Archive upload.
/// </summary>
public class ArchiveFile
{
    /// <summary>Gets or sets the upload's id.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the upload's title.</summary>
    public string ItemTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets the uploader.</summary>
    public string Creator { get; set; } = string.Empty;

    /// <summary>Gets or sets the file's path inside the upload.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether this is the uploaded original (not an archive.org re-encode).</summary>
    public bool Original { get; set; }

    /// <summary>Gets or sets the length in seconds (0 if unknown).</summary>
    public double Seconds { get; set; }

    /// <summary>Gets or sets the video height (0 if unknown).</summary>
    public int Height { get; set; }

    /// <summary>Gets the direct download link.</summary>
    public string Url => "https://archive.org/download/" + Uri.EscapeDataString(ItemId) + "/" + string.Join('/', Name.Split('/').Select(Uri.EscapeDataString));
}
