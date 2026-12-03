# Jellyfin Jumpscare Warnings Plugin

Automatically scans your Jellyfin movie & TV libraries for jumpscares and generates standard UTF-8 `.srt` warning subtitle tracks (both standalone and merged with your normal subtitles) that **Direct Play reliably on Moonfin** and every other Jellyfin client.

Built for **Jellyfin 12.4+ (.NET 10)**.

---

## Features

* **Hybrid Detection Waterfall** (all configurable in Dashboard settings):
  1. **Custom JSON Overrides** (`custom-jumpscares.json` in the plugin's data folder) — add or tweak exact timestamps for any movie or TV episode.
  2. **WhenJumpScare.com** — accurate **TMDB ID** matching from the cached sitemap with Major/Minor severity and runtime-drift checking.
  3. **Where's The Jump?** — Title + Year + IMDb-verified fallback for classic horror catalogs.
  4. **Local FFmpeg Audio-Spike Fallback** — uses Jellyfin's bundled `jellyfin-ffmpeg` to stream mono 4 kHz PCM (zero temp files, minimal RAM) and detect quiet-to-loud horror transients on unlisted movies & TV episodes.
* **Moonfin-Friendly `.srt` Output:**
  * **Standalone warning track:** `Movie Name (2024).en.Jumpscare-Warnings.srt`
  * **Auto-merged track (dialogue + warnings):** `Movie Name (2024).en.Jumpscare-Merged.srt`
  * Automatically extracts embedded MKV/MP4 text subtitles (`SRT`/`ASS`/`MOV_TEXT`/`WebVTT`) via FFmpeg when no external `.srt` exists, and merges warnings cleanly using an interval-splitting timeline merger (no overlapping timestamps!).
  * Uses clean `[!]` / `[~]` ASCII markers so TV fonts never render missing-glyph boxes.
* **Automatic Scanning:**
  * Daily scheduled task (**Dashboard → Scheduled Tasks → Jumpscare Warnings**) + one-click **Run Library Scan Now** button.
  * Automatically scans newly added movies/episodes shortly after import.

---

## Installing in Jellyfin (Recommended: Plugin Repository)

1. In Jellyfin, open **Dashboard → Plugins → Manage Repositories → Add (+)**.
2. Set **Repository Name** to `Jumpscare Warnings`.
3. Paste this **Repository URL**:
   ```text
   https://raw.githubusercontent.com/tinyzguitarz-eng/jellyfin-plugin-jumpscare-warnings/main/manifest.json
   ```
4. Click **Save**, open the **Catalog** tab, find **Jumpscare Warnings**, and click **Install**.
5. **Restart Jellyfin** in TrueNAS Apps.
6. Open **Dashboard → Plugins → Jumpscare Warnings** to configure libraries/options and click **Run Library Scan Now**.

### TrueNAS Write Permissions Check

For Jellyfin (and Moonfin) to automatically discover the generated `.srt` sidecar tracks, the plugin saves them next to each movie/episode file.

* In your TrueNAS Jellyfin app settings, verify your media dataset mount is **NOT** checked as **Read Only**.
* Ensure the TrueNAS Jellyfin user (typically `apps`, UID `568`) has **Write** permission on your media dataset ACL.
* If you prefer to keep media folders strictly read-only, you can set a **Fallback Output Directory** in the plugin settings.

---

## Manual Drop-In Install (Alternative)

1. Download `jellyfin-jumpscare-warnings_1.0.0.0.zip` from [Releases](https://github.com/tinyzguitarz-eng/jellyfin-plugin-jumpscare-warnings/releases).
2. Extract `Jellyfin.Plugin.JumpscareWarnings.dll` and `meta.json` into `<jellyfin-config>/plugins/JumpscareWarnings_1.0.0.0/`.
3. Set ownership (`chown -R 568:568 ...` on TrueNAS) and restart Jellyfin.

---

## Custom Manual Timestamps (`custom-jumpscares.json`)

After the plugin runs once, check its data folder:
```text
<jellyfin-config>/data/plugins/configurations/JumpscareWarnings/   (or <jellyfin-config>/plugins/configurations/)
```
Copy `custom-jumpscares.example.json` to `custom-jumpscares.json` and add any custom movie or TV episode timestamps.

---

## Building From Source

Requires **.NET 10 SDK**:
```bash
dotnet test -c Release
dotnet build Jellyfin.Plugin.JumpscareWarnings/Jellyfin.Plugin.JumpscareWarnings.csproj -c Release
```
