# Jellyfin Jumpscare Warnings Plugin

Automatically scans your Jellyfin movie & TV libraries for jumpscares and generates standard UTF-8 `.srt` warning subtitle tracks (both standalone and merged with your normal subtitles) that **Direct Play reliably on Moonfin** and every other Jellyfin client.

Built for **Jellyfin 12.0+ (.NET 10)**.

---

## Features

* **Interactive Dashboard Jumpscare Manager GUI (`v1.1.0.0`):**
  * Browse **Movies** and expandable **TV Show → Season → Episode** trees with instant search and status/source filters.
  * Inspect every detected jumpscare's timestamp, severity, and detection source (`WhenJumpScare.com`, `Where's The Jump?`, `FFmpeg Audio`, `custom-jumpscares.json`, or `Manual (Custom)`).
  * Toggle individual jumpscares on/off via checkboxes, edit warning prompts inline, or add custom jumpscare prompts at any timestamp—with instant `.srt` regeneration and durable overrides (`item-overrides.json`).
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

1. Download `jellyfin-jumpscare-warnings_1.2.3.0.zip` from [Releases](https://github.com/tinyzguitarz-eng/jellyfin-plugin-jumpscare-warnings/releases).
2. Extract `Jellyfin.Plugin.JumpscareWarnings.dll`, `thumb.png`, and `meta.json` into `<jellyfin-config>/plugins/JumpscareWarnings_1.2.3.0/`.
3. Set ownership (`chown -R 568:568 ...` on TrueNAS) and restart Jellyfin.

---

## Patch Notes

Full history is maintained in [PATCH_NOTES.md](PATCH_NOTES.md).

### v1.2.3.0 (2026-12-07)
* **Bulk Selection & Filter Rescanning:** Added checkboxes next to every Movie, TV Show, Season, and Episode in the Manager GUI with a pinned **Select All** checkbox and **Rescan Selected** button (with live progress bar & cancel). Filter by any status/source (e.g. `Unscanned Items` or `Has Audio Discrepancy`), click **Select All**, and rescan the entire filtered batch at once.
* **Per-Scare Discrepancy Timestamp Dropdown:** Jumpscares flagged with an audio timing discrepancy now display a dropdown directly underneath showing both the **API timestamp** and **FFmpeg audio timestamp**, letting you manually choose which timestamp to use per scare and persist your choice in `item-overrides.json`.

### v1.2.2.0 (2026-12-07)
* **Always-Run FFmpeg Alongside API Matches:** New setting to run FFmpeg audio detection even on API-matched movies to catch extra unlisted scares and cache audio profiles.
* **API-vs-Audio Timestamp Verification & Trust-FFmpeg Setting:** New setting cross-checks API timestamps against local audio signatures (`±12s`) to detect timing offsets (`> 1.5s`). Choose between flagging discrepancies in the Manager GUI (with a new **Has Audio Discrepancy** filter) or automatically trusting the FFmpeg audio timestamp in generated `.srt` subtitles.

### v1.2.1.0 (2026-12-04)
* **Major-Only GUI Checkbox Sync:** Checking **Major Jumpscares Only** now keeps minor scares listed in the Manager GUI but unchecks/disables them by default so the GUI matches your `.srt` subtitles (you can still manually re-enable individual minor scares).
* **Ignore & Delete Minor Scares Option:** Added a conditional sub-checkbox under **Major Jumpscares Only** that ignores minor scares on future scans and permanently deletes existing scanned minor scares when you save settings.

### v1.2.0.0 (2026-12-04)
* **Overhauled 16 kHz Multi-Band Audio Detector:** Dramatically reduced false positives on dialogue spikes, normal scene transitions, and action sequences using sub-bass (`<220 Hz`) + high-frequency stinger (`>2.5 kHz`) spectral gating, `preP90` quiet-suspense verification, `p99` peak gating, and an action-scene volatility suppressor.
* **Instant Audio Re-Tuning:** Caches compact binary audio profiles per scanned file and adds a **Save & Re-apply Tuning to Cached Audio Scans** button in Dashboard settings to re-evaluate sensitivity in seconds without re-running FFmpeg.

### v1.1.1.0 (2026-12-04)
* Added **automatic instant `.srt` backfill** on startup and on-demand—imports timestamps and Major/Minor severities straight from existing `.Jumpscare-Warnings.srt` / `.Jumpscare-Merged.srt` files so `v1.0.0.0`-scanned titles populate in the GUI without re-running FFmpeg.
* Added custom 16:9 **Retro Horror Cinema** plugin artwork (`thumb.png` / `imageUrl`) for the Jellyfin Dashboard and Plugin Catalog.

### v1.1.0.0 (2026-12-04)
* Added the interactive **Library & Jumpscare Manager** tab in **Dashboard → Plugins → Jumpscare Warnings** with live search, media/status/source filters, and **TV Show → Season → Episode** dropdowns.
* Added per-item jumpscare inspection showing timestamps, severity (`MAJOR` / `Minor`), detection source (`WhenJumpScare.com`, `Where's The Jump?`, `FFmpeg Audio`, `custom-jumpscares.json`, `Manual (Custom)`), and database notes.
* Added per-jumpscare **Enable / Disable** checkboxes, inline custom prompt editing, and an **Add Custom Jumpscare Trigger** form (custom timestamp + warning text) with delete support.
* Added durable `item-overrides.json` persistence (survives scan cache clears and rescans), instant `.srt` regeneration, and automatic cleanup of stale `.srt` files when all scares on an item are disabled.
* Added on-demand **Scan / Rescan This Item** button and broadened binary compatibility to **Jellyfin 12.0+** (`targetAbi: 12.0.0.0`).

### v1.0.0.0 (2026-12-03)
* Initial release with hybrid jumpscare detection waterfall (`custom-jumpscares.json` → `WhenJumpScare.com` → `Where's The Jump?` → local FFmpeg audio-spike fallback), Moonfin-friendly standalone and merged `.srt` generation, daily scheduled task, and auto-scan on new imports.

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
