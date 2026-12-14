using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Searches OK.ru (Odnoklassniki). It has no public search API, so this reads the video ids from its search page
/// (links like /video/250725270864) and then asks yt-dlp, which supports OK.ru, for each video's title and length.
/// </summary>
public static class OkRuSearch
{
    private static readonly HttpClient Client = CreateClient();

    /// <summary>
    /// Searches OK.ru.
    /// </summary>
    /// <param name="ytDlp">yt-dlp.</param>
    /// <param name="queries">Search terms.</param>
    /// <param name="perQuery">Videos to check per search.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Videos (title, link, length, thumbnail, uploader).</returns>
    public static async Task<List<(string Url, string Title, double Duration, string Thumbnail, string Uploader)>> SearchAsync(
        YtDlpLocator ytDlp, IEnumerable<string> queries, int perQuery, CancellationToken ct)
    {
        var ids = new List<string>();
        foreach (var q in queries)
        {
            var html = await Client.GetStringAsync("https://ok.ru/video/search?st.query=" + Uri.EscapeDataString(q), ct).ConfigureAwait(false);
            foreach (var id in Regex.Matches(html, @"/video/(\d{6,})").Select(m => m.Groups[1].Value).Distinct().Take(perQuery))
            {
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
        }

        if (ids.Count == 0)
        {
            return new List<(string, string, double, string, string)>();
        }

        // Get each video's real title and length from yt-dlp, a few at a time.
        var exe = await ytDlp.GetAsync(ct).ConfigureAwait(false);
        using var gate = new SemaphoreSlim(4, 4);
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var url = "https://ok.ru/video/" + id;
                var (code, output) = await YtDlpLocator.RunAsync(
                    exe,
                    new[] { "--dump-json", "--skip-download", "--no-warnings", "--no-playlist", url },
                    null,
                    ct).ConfigureAwait(false);
                var line = output.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith('{'));
                if (code != 0 || line == null)
                {
                    return ((string Url, string Title, double Duration, string Thumbnail, string Uploader)?)null;
                }

                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                var title = Str(e, "title");
                if (title.Length == 0)
                {
                    return null;
                }

                var duration = e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                var uploader = Str(e, "uploader");
                return (url, title, duration, Str(e, "thumbnail"), uploader);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        return results.Where(r => r != null).Select(r => r!.Value).ToList();
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // OK.ru serves its normal search page to ordinary browsers.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-GB,en;q=0.9");
        return client;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}
