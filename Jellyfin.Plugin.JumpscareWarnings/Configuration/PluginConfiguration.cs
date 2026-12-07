using Jellyfin.Plugin.JumpscareWarnings.Models;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JumpscareWarnings.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    // --- Detection sources ---

    /// <summary>
    /// Enable TMDB-matched lookups against WhenJumpScare.com.
    /// </summary>
    public bool EnableWhenJumpScare { get; set; } = true;

    /// <summary>
    /// Enable Title+Year fallback lookups against WheresTheJump.com.
    /// </summary>
    public bool EnableWheresTheJump { get; set; } = true;

    /// <summary>
    /// Enable local custom-jumpscares.json overrides in the plugin data directory.
    /// </summary>
    public bool EnableCustomJson { get; set; } = true;

    /// <summary>
    /// Enable local FFmpeg audio-spike fallback detection when a title isn't in online databases.
    /// </summary>
    public bool EnableFfmpegFallback { get; set; } = true;

    /// <summary>
    /// Always run local FFmpeg audio detection even when a movie already matched an API/database provider,
    /// appending additional distinct FFmpeg-detected spikes outside ±15s of API timestamps.
    /// </summary>
    public bool AlwaysRunFfmpegWithApi { get; set; }

    /// <summary>
    /// Cross-check API jumpscare timestamps against the local FFmpeg audio signature (±12s) to detect timing offsets.
    /// </summary>
    public bool VerifyApiTimestampsWithAudio { get; set; }

    /// <summary>
    /// When VerifyApiTimestampsWithAudio finds a mismatch (&gt;1.5s), automatically use the FFmpeg timestamp instead of the API timestamp.
    /// When false, keeps the API timestamp and flags the discrepancy in the Manager GUI.
    /// </summary>
    public bool TrustFfmpegOverApi { get; set; }

    // --- Scan scope ---

    /// <summary>
    /// Automatically scan newly added movies/episodes shortly after they are added to Jellyfin.
    /// </summary>
    public bool ScanOnItemAdded { get; set; } = true;

    /// <summary>
    /// Include Movies in automatic scans.
    /// </summary>
    public bool IncludeMovies { get; set; } = true;

    /// <summary>
    /// Include TV Episodes in automatic scans.
    /// </summary>
    public bool IncludeEpisodes { get; set; } = true;

    /// <summary>
    /// Library folder IDs to scan. Empty means all Movie/TV libraries.
    /// </summary>
    public string[] SelectedLibraryIds { get; set; } = [];

    /// <summary>
    /// Optional comma-separated genre filter (e.g. "Horror, Thriller, Mystery"). Empty means all genres.
    /// </summary>
    public string GenreFilterCsv { get; set; } = string.Empty;

    /// <summary>
    /// When true, ignores the scan cache on the next scheduled run and resets to false afterwards.
    /// </summary>
    public bool ForceRescan { get; set; }

    // --- Subtitle generation (Moonfin-friendly SRT) ---

    /// <summary>
    /// Generate a standalone warning-only .srt sidecar track.
    /// </summary>
    public bool GenerateStandaloneSubtitle { get; set; } = true;

    /// <summary>
    /// Generate a merged .srt sidecar combining existing subtitles + jumpscare warnings when available.
    /// </summary>
    public bool GenerateMergedSubtitle { get; set; } = true;

    /// <summary>
    /// If no external .srt file exists, extract an embedded text subtitle track (SRT/ASS/MOV_TEXT/WebVTT) via FFmpeg to merge with warnings.
    /// </summary>
    public bool ExtractEmbeddedSubtitlesForMerge { get; set; } = true;

    /// <summary>
    /// ISO-639 language code used for generated filenames and matching existing subtitles (e.g. "en").
    /// </summary>
    public string SubtitleLanguage { get; set; } = "en";

    /// <summary>
    /// Track tag appended to standalone warning sidecars: {Movie}.{lang}.{tag}.srt
    /// </summary>
    public string StandaloneTrackTag { get; set; } = "Jumpscare-Warnings";

    /// <summary>
    /// Track tag appended to merged sidecars: {Movie}.{lang}.{tag}.srt
    /// </summary>
    public string MergedTrackTag { get; set; } = "Jumpscare-Merged";

    /// <summary>
    /// How many seconds before a jumpscare the warning begins.
    /// </summary>
    public int LeadTimeSeconds { get; set; } = 5;

    /// <summary>
    /// Show a 1-second live countdown ("in 5... 4... 3...") instead of a single static warning line.
    /// </summary>
    public bool UseLiveCountdown { get; set; } = true;

    /// <summary>
    /// Only emit warnings for Major jumpscares by default (keeps minor startles disabled in the Manager GUI).
    /// </summary>
    public bool MajorScaresOnly { get; set; }

    /// <summary>
    /// When MajorScaresOnly is enabled, completely ignores minor scares during scans and deletes existing scanned minor scares.
    /// </summary>
    public bool DeleteMinorScares { get; set; }

    /// <summary>
    /// Include community spoiler description in warning text (off by default to keep warnings spoiler-free).
    /// </summary>
    public bool IncludeDescriptionInWarning { get; set; }

    /// <summary>
    /// Mark locally FFmpeg-detected scares with [~] (estimated) vs [!] (database verified).
    /// </summary>
    public bool DistinguishEstimatedWarnings { get; set; } = true;

    // --- Audio detector tuning ---

    /// <summary>
    /// Sensitivity preset for local FFmpeg audio-spike fallback detection.
    /// </summary>
    public AudioSensitivity AudioSensitivity { get; set; } = AudioSensitivity.Medium;

    /// <summary>
    /// Minimum seconds between two separate audio-detected spikes.
    /// </summary>
    public int AudioCooldownSeconds { get; set; } = 25;

    /// <summary>
    /// Ignore spikes in the first and last N seconds (opening logos and end credits).
    /// </summary>
    public int AudioIgnoreEdgeSeconds { get; set; } = 60;

    /// <summary>
    /// Maximum audio-detected spikes kept per hour of runtime (prevents noisy action movies from spamming).
    /// </summary>
    public int MaxAudioDetectionsPerHour { get; set; } = 8;

    // --- Storage / TrueNAS ---

    /// <summary>
    /// Optional fallback directory for generated .srt files if TrueNAS media folders are mounted read-only.
    /// Leave empty to write standard sidecar .srt files directly alongside media files.
    /// </summary>
    public string FallbackOutputDirectory { get; set; } = string.Empty;
}
