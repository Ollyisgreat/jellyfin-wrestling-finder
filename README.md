# Wrestling Finder for Jellyfin

A Jellyfin plugin that finds wrestling events and weekly TV episodes and downloads them into your library.

**Event / PPV**
1. Type an event however you like: `Elimination Chamber 2025`, `ec 25`, `WM 41`, `rumble 2024`.
2. It looks the event up on Wikipedia and names it with the promotion in front, e.g. **WWE Elimination Chamber 2025**.
3. It's saved as `<Library>/<Folder>/WWE Elimination Chamber 2025/WWE Elimination Chamber 2025.mkv`.

**TV episode**
1. Type a show (`Raw`, `SmackDown`, `Dynamite`, `Nitro`…) and pick the date it aired.
2. It only marks videos as a match if the title has that date (written any common way) and they're long enough.
3. It's saved as `<Library>/Raw/Season 2024/WWE Raw - 2024-03-04.mkv`.
4. Or choose **A month** or **A whole year**: it gets the real air dates from TVmaze, searches each episode, ticks the ones with a sure match (you can change the pick for any date or untick it), then **Download ticked** queues them all.

**Built-in catalogue**
- About 4,400 dated shows and PPVs from the Wrestling Chronology app's community catalogue are built in: WWF/WWE 1995–2005 (Raw, SmackDown, Heat, PPVs), WCW 1983–2001 (Nitro, Thunder, Saturday Night, Worldwide, Clash of the Champions, PPVs…), ECW 1995–2005 and TNA 2002–2015.
- Catalogue matches are checked first and shown at the top with a **Catalogue** badge; they're known to be the right show and date.
- Month/year searches skip the web for dates the catalogue already has, so old shows are quick. Both can be switched off in Settings.
- **Scan for new videos** (in the Catalogue panel) goes through the app's own source list (about 370 Internet Archive collections and its official YouTube playlists) and adds uploads the catalogue doesn't have yet. It reads dates from file names (98% correct in testing; anything it can't date is skipped, not guessed). It only runs when you press the button, and you can pause, resume or cancel it; finds are kept.
- The catalogue is links and metadata only; the videos stay on their hosts (mostly Internet Archive). Rebuild it from a newer APK with `tools/build_catalogue.py`.

**Both**
- Every result shows its source, uploader, **length** and a **direct link**, so you can check it first. Short clips and highlights are hidden (tick *Show hidden results* to see them).
- **Save to**: pick a library, then a folder inside it (e.g. `Raw`, `SmackDown`, `PPVs`) or create a new one. A preview shows the exact file name before you download. Your choices are remembered.
- No images or metadata are written; Jellyfin handles all artwork itself.
- If the file's already there, it tells you instead of downloading again.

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
2. Use a **Shows** library for weekly episodes and a **Movies** (or Home Videos) library for events, if you want Jellyfin to sort them properly.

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

# TV Show Finder for Jellyfin

Find and download episodes of (mainly classic) TV shows.

1. **Find the show**: type its name and pick it from the list (show details and episode numbers come from TVmaze).
2. **Choose what to find**: **One episode**, **A season**, **Whole series**, or **Missing episodes** (compares with what's already in your Jellyfin library).
3. **Internet Archive first**: classic shows are usually uploaded as one big item, so the plugin looks *inside* the show's uploads and matches each file by `S01E03`, `1x03`, a `Season 1/03.mp4` folder layout or the episode title. YouTube, Dailymotion and OK.ru are searched too.
4. Every result shows its source, length and a link to check it. Clips, trailers and anything much shorter than the episode's running time are hidden.
5. For a season/series, each episode gets a row with the best match ticked; change the pick or untick, then **Download ticked**.
6. Saved as `<Library>/<Show>/Season 01/<Show> - S01E03.mkv`. If the show's already in your library, new episodes go into its existing folder, matching its season-folder style. Specials go in `Specials` as `S00Exx`.

Dead links (removed or blocked uploads) are retried, then another copy of the same episode is tried automatically. Install it from the same plugin repository as the others.
