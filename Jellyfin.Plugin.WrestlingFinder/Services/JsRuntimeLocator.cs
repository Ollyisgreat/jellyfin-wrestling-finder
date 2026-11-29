using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Finds (or downloads) a JavaScript runtime. Since late 2025 yt-dlp needs one (Deno preferred)
/// to solve YouTube's challenges; without it YouTube returns "Requested format is not available".
/// </summary>
public class JsRuntimeLocator
{
    private readonly ILogger<JsRuntimeLocator> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<string>? _args;
    private bool _downloadFailed;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsRuntimeLocator"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public JsRuntimeLocator(ILogger<JsRuntimeLocator> logger)
    {
        _logger = logger;
    }

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static string DenoExe => IsWindows ? "deno.exe" : "deno";

    private static string LocalDir => Path.Combine(Plugin.Instance!.DataFolderPath, "deno");

    /// <summary>
    /// Gets the yt-dlp arguments that enable a JS runtime (empty if none could be found).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Arguments.</returns>
    public async Task<List<string>> GetArgsAsync(CancellationToken cancellationToken)
    {
        if (_args != null)
        {
            return new List<string>(_args);
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_args != null)
            {
                return new List<string>(_args);
            }

            var deno = await FindDenoAsync(cancellationToken).ConfigureAwait(false);
            List<string> args;
            if (deno != null)
            {
                _logger.LogInformation("Using Deno at {Path} for yt-dlp", deno);
                args = new List<string> { "--js-runtimes", "deno:" + deno };
            }
            else if (await WorksAsync("node", cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("Using Node.js for yt-dlp");
                args = new List<string> { "--no-js-runtimes", "--js-runtimes", "node" };
            }
            else
            {
                _logger.LogWarning("No JavaScript runtime available; YouTube downloads may fail");
                return new List<string>();
            }

            // Lets yt-dlp fetch its challenge-solver script if this yt-dlp build doesn't include it.
            args.AddRange(new[] { "--remote-components", "ejs:github" });
            _args = args;
            return new List<string>(_args);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string?> FindDenoAsync(CancellationToken cancellationToken)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>
        {
            Path.Combine(LocalDir, DenoExe),
            "/usr/local/bin/deno",
            "/usr/bin/deno",
            "/opt/homebrew/bin/deno"
        };
        if (!string.IsNullOrEmpty(home))
        {
            candidates.Add(Path.Combine(home, ".deno", "bin", DenoExe));
        }

        foreach (var c in candidates)
        {
            if (File.Exists(c) && await WorksAsync(c, cancellationToken).ConfigureAwait(false))
            {
                return c;
            }
        }

        if (await WorksAsync("deno", cancellationToken).ConfigureAwait(false))
        {
            return "deno";
        }

        if (_downloadFailed || !Plugin.Instance!.Configuration.AutoInstallYtDlp)
        {
            return null;
        }

        try
        {
            var path = await DownloadAsync(cancellationToken).ConfigureAwait(false);
            if (path != null && await WorksAsync(path, cancellationToken).ConfigureAwait(false))
            {
                return path;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not download Deno");
        }

        _downloadFailed = true;
        return null;
    }

    private static async Task<bool> WorksAsync(string exe, CancellationToken cancellationToken)
    {
        try
        {
            var (code, _) = await YtDlpLocator.RunAsync(exe, new[] { "--version" }, null, cancellationToken).ConfigureAwait(false);
            return code == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<string?> DownloadAsync(CancellationToken cancellationToken)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        string? asset = null;
        if (IsWindows)
        {
            asset = "deno-x86_64-pc-windows-msvc.zip";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            asset = arm ? "deno-aarch64-apple-darwin.zip" : "deno-x86_64-apple-darwin.zip";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                 && RuntimeInformation.OSArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            asset = arm ? "deno-aarch64-unknown-linux-gnu.zip" : "deno-x86_64-unknown-linux-gnu.zip";
        }

        if (asset == null)
        {
            return null;
        }

        var url = "https://github.com/denoland/deno/releases/latest/download/" + asset;
        _logger.LogInformation("Downloading Deno from {Url}", url);

        var dir = LocalDir;
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, asset);

        using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinWrestlingFinder/1.0");
            using var response = await client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var fs = File.Create(zip);
            await response.Content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
        }

        ZipFile.ExtractToDirectory(zip, dir, true);
        File.Delete(zip);

        var exe = Directory.EnumerateFiles(dir, DenoExe, SearchOption.AllDirectories).FirstOrDefault();
        if (exe == null)
        {
            return null;
        }

        if (!IsWindows)
        {
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                      | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                      | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return exe;
    }
}
