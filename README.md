# Wrestling Finder for Jellyfin

A Jellyfin plugin that finds wrestling events and downloads them into your library.

1. **Type an event**, however you like: `Elimination Chamber 2025`, `ec 25`, `WM 41`, `rumble 2024`.
   The plugin checks Wikipedia and shows the proper event names it finds. The best match is picked for you, and you can click a different one.
2. **It searches** YouTube, the Internet Archive and Dailymotion for the chosen event.
3. **You see every result** with its thumbnail, source, uploader, **length** and a **direct link**, so you can open the video and check it yourself.
   - Anything shorter than **50 minutes** (you can change this) or titled like a highlight, preview, reaction or review is hidden, so you only see possible full shows.
   - Tick **Show hidden results** to see everything.
4. **Choose a library** from the dropdown and **click Download** on the one you want. It's saved as `<Library folder>/<Event Name>/<Event Name>.mkv` with a poster, and Jellyfin scans the library automatically.

## Install

### Option A: plugin repository (easiest, gets updates)
1. Jellyfin → **Dashboard → Plugins → Repositories → +**
2. Name: `Wrestling Finder`
   URL: `https://github.com/Ollyisgreat/jellyfin-wrestling-finder/releases/latest/download/manifest.json`
3. **Catalog** → *Wrestling Finder* → Install, then restart Jellyfin.

### Option B: manual
Download the zip from [Releases](../../releases), unzip it into a `WrestlingFinder` folder inside Jellyfin's `plugins` directory, and restart Jellyfin.

Requires **Jellyfin 12.3 or newer**.

## Setup
1. Open **Wrestling Finder** from the Jellyfin side menu (or Dashboard → Plugins → Wrestling Finder).
2. Pick where to save from the **Save to library** dropdown, which lists every folder of your Jellyfin libraries. The last one you used is remembered.

**yt-dlp** does the downloading. If it isn't installed on the server, the plugin downloads it automatically into its own data folder. It also works in the official Docker image. Sites change often, so use **Settings → Update yt-dlp** if downloads start failing. Jellyfin's own ffmpeg is used to merge video and audio.

## Settings
| Setting | Default | |
|---|---|---|
| Minimum length | 50 min | Shorter results are hidden as highlights |
| Results per site | 10 | |
| Max quality | 1080p | |
| Sources | YouTube, Internet Archive, Dailymotion | Turn each on or off |
| Scan after download | On | |

## Note
Only download videos you have the right to. Many full-event uploads on these sites are unofficial.

## URL Downloader (second plugin in this repo)

Paste any video link (YouTube, OK.ru, Dailymotion... anything yt-dlp supports), optionally give it a name, pick a library folder, and it downloads straight into Jellyfin.

- Installs from the same plugin repository above: **Catalog → URL Downloader**.
- Opens from the Jellyfin side menu (**URL Downloader**). Shows progress, speed, ETA and a log for each download.
- Downloads yt-dlp and Deno (needed for YouTube) automatically, keeps yt-dlp updated, and retries other formats if a site refuses one.
- **Age-restricted YouTube videos:** export `cookies.txt` with the "Get cookies.txt LOCALLY" browser extension and paste it into **Settings → Cookies**.
- **Jellyfin 12.2:** the catalog targets 12.3; download `url-downloader_<version>_jellyfin-12.2.zip` from [Releases](../../releases) and install it manually instead.

## Quick Editor (third plugin in this repo)

One page to edit a show's or movie's metadata and images, including every season and episode.

- Installs from the same plugin repository above: **Catalog → Quick Editor**. Works on **Jellyfin 12.2 and 12.3**.
- Opens from **Dashboard → Quick Editor** (under Plugins in the left sidebar), or full screen at `https://your-server/QuickEditor`. It uses your Jellyfin login, so sign in as an administrator.
- **Images:** click a box (poster, backdrop, logo, thumb, banner, clear art, season poster, episode still), then Ctrl+V an image or image URL, or drag one onto it. Images save immediately.
- **Metadata:** type into the fields, or use **Paste metadata** to fill them from JSON (TMDB/OMDb style) or `Key: value` lines.
- **Episodes:** open a season → **Bulk paste episodes** → paste a Wikipedia episode table, spreadsheet rows, `1. Title` lines or TMDB JSON → Preview → Apply.
- Changed fields turn yellow; **Save all** (or Ctrl+S) saves them. Tick **Lock metadata** so Jellyfin's refreshes don't overwrite your edits.

## Build it yourself
```
dotnet publish Jellyfin.Plugin.WrestlingFinder -c Release -o out
dotnet publish Jellyfin.Plugin.UrlDownloader -c Release -o out-udl
dotnet publish Jellyfin.Plugin.QuickEditor -c Release -o out-qe
```
Pushing to `main` builds all three plugins with GitHub Actions and publishes a release with `manifest.json`.
