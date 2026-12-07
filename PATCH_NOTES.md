# Patch Notes

All notable changes to **Jellyfin Jumpscare Warnings** are documented in this file.

---

## v1.2.3.0 — 2026-12-07

### Bulk Selection & Filter Rescanning + Per-Scare Discrepancy Timestamp Picker
* **Checkboxes, Select All & Rescan Selected:** Added checkboxes next to every Movie, TV Show, Season, and Episode in the **Library & Jumpscare Manager** catalog, plus a pinned **Select All** bar and **Rescan Selected** button at the top of the list.
* **Scan Everything Matching Any Filter:** Filtering the catalog (e.g. **Unscanned Items**, **Has Audio Discrepancy**, a specific detection source, or a search query) and clicking **Select All** selects all matching items—including matching episodes inside collapsed TV Shows/Seasons—so you can bulk-rescan an entire filter in one click with a live background progress bar and **Cancel** button.
* **Per-Scare API vs. FFmpeg Timestamp Dropdown:** Whenever a jumpscare has an audio timing discrepancy, a dropdown box now appears directly underneath that scare showing both the **API timestamp** and the **FFmpeg audio timestamp** (with signed `±` offset). Picking either option updates the row immediately, persists durably in `item-overrides.json` (overriding the global default for that scare), and writes the chosen timestamp into your `.srt` subtitles when you click **Save Changes & Update .srt**.

---

## v1.2.2.0 — 2026-12-07

### Always-Run FFmpeg & API-vs-Audio Timestamp Verification
* **Always Run FFmpeg Alongside API Matches:** Added a checkbox in **Scanner & Subtitle Settings** (`Always run FFmpeg audio scan even when API scares are found`) so FFmpeg 16 kHz audio detection still runs on WhenJumpScare / Where's The Jump matches, caching the audio profile and appending any extra unlisted audio spikes (`> ±15s` from API timestamps).
* **API-vs-Audio Timestamp Signature Check:** Added a checkbox (`Verify API timestamps against local FFmpeg audio signature`) that cross-checks each API timestamp against your local file's audio waveform (`±12s`) to catch release/cut timing offsets (e.g., an API scare arriving 3 seconds late) while ignoring silent visual-only scares.
* **Trust FFmpeg Over API or Flag Discrepancies in GUI:** Added a conditional sub-checkbox (`Trust FFmpeg timestamp over API when timestamps don't match`):
  * **When unchecked:** Keeps the API timestamp and flags mismatches directly in the **Library & Jumpscare Manager** GUI (both on the item badge, via a new **Has Audio Discrepancy** filter, and on the exact jumpscare row showing the FFmpeg spike time and `±` offset).
  * **When checked:** Automatically uses the FFmpeg audio spike timestamp in generated `.srt` subtitles and displays the applied shift in the Manager GUI. Toggling this setting immediately updates `.srt` files for cached items without re-running FFmpeg.

---

## v1.2.1.0 — 2026-12-04

### Major-Only Manager GUI Sync & Conditional "Ignore and Delete Minor Scares" Option
* **Manager GUI Checkbox Sync for Major-Only Mode:** Checking **Major Jumpscares Only** now keeps minor scares visible in the **Library & Jumpscare Manager** GUI with their `On` checkboxes disabled (`unchecked`) by default so the Manager GUI and badge counts (`enabled/total`) match the generated `.srt` subtitles—while still allowing you to manually check individual minor scares if desired.
* **Conditional "Ignore and delete minor scares completely" Option:** Checking **Major Jumpscares Only** now reveals a second indented checkbox underneath it. When enabled, minor scares are completely ignored during future scans/backfills/re-tunings and existing scanned minor scares are permanently deleted from cached items and `.srt` files as soon as you save settings.

---

## v1.2.0.0 — 2026-12-04

### Overhauled 16 kHz Multi-Band Audio Detector (Dialogue & Action False-Positive Rejection)
* **16 kHz Multi-Band Analysis:** Upgraded local FFmpeg PCM streaming from 4 kHz to 16 kHz (`0–8 kHz`) and added per-window sub-bass (`<220 Hz`) and high-frequency stinger (`>2.5 kHz`) energy tracking to separate true horror stingers/impacts from mid-band spoken dialogue spikes.
* **True Quiet-Suspense Gate (`preP90`):** Replaced median-only pre-scare checking (which was fooled by 2-second pauses between spoken sentences) with a 90th-percentile preceding quietness check over `[-5.0s, -0.75s]`.
* **Action-Scene Volatility Suppressor & Tighter Presets:** Added `p99` movie-relative loudness gating, sustained shock follow-through (rejecting brief clicks/consonants), a `[-25s, -4s]` active action-sequence suppressor, and stricter `Low` / `Medium (Balanced)` / `High` thresholds (defaults updated to `25s` cooldown and `8` max detections/hour).
* **Instant Re-Tuning Cache:** Saves a compact binary audio profile (`audio-profiles/{itemId}.bin`) per FFmpeg-scanned title and adds a **Save & Re-apply Tuning to Cached Audio Scans** button in Dashboard Settings so changing sensitivity recalculates cached scans and updates `.srt` files in seconds without re-running FFmpeg.

---

## v1.1.1.0 — 2026-12-04

### Instant `.srt` Timestamp Backfill & Dashboard Artwork
* **Automatic Instant `.srt` Backfill:** Automatically imports jumpscare timestamps, Major/Minor severities, and descriptions directly from existing `*.Jumpscare-Warnings.srt` (or `*.Jumpscare-Merged.srt`) sidecar files on disk—both in the background right after Jellyfin starts and immediately when opening any item in the GUI—so titles scanned in `v1.0.0.0` populate in seconds without re-running FFmpeg or web lookups.
* **Jellyfin Dashboard & Catalog Artwork:** Added custom 16:9 Retro Horror Cinema plugin artwork (`images/thumb.png` bundled in the release package with `meta.json` `imagePath` + `manifest.json` `imageUrl`).

---

## v1.1.0.0 — 2026-12-04

### Interactive Library & Jumpscare Manager GUI
* **Two-Tab Dashboard UI:** Split **Dashboard → Plugins → Jumpscare Warnings** into **Library & Jumpscare Manager** (default) and **Scanner & Subtitle Settings**.
* **Search & Filters:** Added instant search across Movie titles, TV Show names, and Episode titles, plus filters for **Media Type** (`All`, `Movies Only`, `TV Shows Only`) and **Status / Detection Source** (`Has Jumpscares`, `Has Enabled Jumpscares`, `No Jumpscares Found`, `Unscanned`, `Customized / Manual Edits`, `WhenJumpScare.com`, `Where's The Jump?`, `FFmpeg Audio`, `custom-jumpscares.json`, `Manual (Custom)`).
* **Hierarchical Library Browser:** Click any **Movie**, or expand **TV Show → Season → Episode** dropdowns (matching shows and seasons auto-expand while searching or filtering).
* **Per-Item Jumpscare Inspector:**
  * Lists every detected jumpscare with its **timestamp** (`HH:MM:SS`), **severity** (`MAJOR` / `Minor`), **detection source** (`WhenJumpScare.com (TMDB)`, `Where's The Jump?`, `FFmpeg Audio Analysis` with confidence %, `custom-jumpscares.json`, or `Manual (Custom)`), and community notes.
  * Added per-jumpscare **Enable / Disable** checkboxes (plus **Enable All** / **Disable All**) and inline **Custom Prompt / Trigger** editing.
  * Added **Add Custom Jumpscare Trigger** form supporting `HH:MM:SS`, `MM:SS`, or raw seconds, `Major` / `Minor` severity, and custom warning text displayed directly in `.srt` countdowns and `NOW` cues (with **Delete** buttons for custom rows).
  * Added **Scan / Rescan This Item** button right in the header for scanning individual items on demand or backfilling items scanned in `v1.0.0.0`.

### Persistence, Subtitles & Compatibility
* **Durable Overrides (`item-overrides.json`):** Stored user enable/disable edits, custom prompts, and custom triggers separately from `scan-cache.json` so clearing the scan cache or rescanning never wipes manual edits.
* **Instant `.srt` Updates & Cleanup:** Saving edits or adding/deleting custom triggers immediately regenerates standalone and merged `.srt` files—and automatically deletes stale warning `.srt` sidecars if all scares on an item are disabled.
* **Broadened Jellyfin 12.x Compatibility:** Built against `Jellyfin.Controller 12.0.0` (`targetAbi: 12.0.0.0`) so the plugin runs across all Jellyfin 12.0–12.4+ servers.

---

## v1.0.0.0 — 2026-12-03

### Initial Release
* **Hybrid Detection Waterfall:** `custom-jumpscares.json` → `WhenJumpScare.com` (TMDB-matched sitemap + JSON-LD) → `Where's The Jump?` (Title + Year + IMDb-verified) → local `jellyfin-ffmpeg` 4 kHz mono PCM quiet-to-loud transient detector.
* **Moonfin-Friendly `.srt` Output:** Generates standard UTF-8 standalone warning tracks (`*.en.Jumpscare-Warnings.srt`) and non-overlapping interval-split merged dialogue + warning tracks (`*.en.Jumpscare-Merged.srt`), including FFmpeg extraction of embedded MKV/MP4 text subtitles.
* **Automation & Settings:** Added daily scheduled library scan task, automatic scan hook for newly imported movies/episodes, persistent `scan-cache.json`, and Jellyfin Dashboard configuration page.
