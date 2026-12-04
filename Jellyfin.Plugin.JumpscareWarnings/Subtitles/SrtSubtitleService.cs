using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Subtitles;

public sealed record SubtitleGenerationOutcome(
    string? StandalonePath,
    string? MergedPath,
    bool UsedEmbeddedExtraction,
    string? Note,
    bool DeletedExistingFiles = false);

/// <summary>
/// Builds, merges, extracts, and writes Moonfin-compatible UTF-8 .srt warning subtitle tracks.
/// Uses an exact event-sweep interval merger so overlapping warning banners and dialogue lines
/// never produce colliding timestamps on strict TV/mobile players.
/// </summary>
public sealed partial class SrtSubtitleService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> TextSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "webvtt", "vtt", "mov_text", "text", "ttml"
    };

    private static readonly Dictionary<string, string[]> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = ["en", "eng", "english"],
        ["es"] = ["es", "spa", "spanish"],
        ["fr"] = ["fr", "fre", "fra", "french"],
        ["de"] = ["de", "ger", "deu", "german"],
        ["it"] = ["it", "ita", "italian"],
        ["pt"] = ["pt", "por", "portuguese"],
        ["ja"] = ["ja", "jpn", "japanese"],
        ["ko"] = ["ko", "kor", "korean"],
        ["nl"] = ["nl", "dut", "nld", "dutch"],
        ["sv"] = ["sv", "swe", "swedish"]
    };

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<SrtSubtitleService> _logger;

    public SrtSubtitleService(IMediaEncoder mediaEncoder, ILogger<SrtSubtitleService> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    public async Task<SubtitleGenerationOutcome> GenerateSubtitlesAsync(
        BaseItem item,
        JumpscareLookupResult lookup,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        string mediaPath = item.Path;
        string? mediaDir = Path.GetDirectoryName(mediaPath);
        string baseFileName = Path.GetFileNameWithoutExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(mediaDir) || string.IsNullOrWhiteSpace(baseFileName))
        {
            return new SubtitleGenerationOutcome(null, null, false, "Invalid media path.");
        }

        string lang = SanitizeTag(config.SubtitleLanguage, "en").ToLowerInvariant();
        string standaloneTag = SanitizeTag(config.StandaloneTrackTag, "Jumpscare-Warnings");
        string mergedTag = SanitizeTag(config.MergedTrackTag, "Jumpscare-Merged");

        TimeSpan? mediaDuration = item.RunTimeTicks.HasValue
            ? TimeSpan.FromTicks(item.RunTimeTicks.Value)
            : null;

        List<SrtCue> warningCues = BuildWarningCues(lookup, config, mediaDuration);
        if (warningCues.Count == 0)
        {
            bool deletedAny = TryDeleteExistingSidecars(mediaDir, config.FallbackOutputDirectory, baseFileName, lang, standaloneTag, mergedTag);
            return new SubtitleGenerationOutcome(
                null,
                null,
                false,
                deletedAny
                    ? "No active jumpscare warnings; removed existing warning SRT files."
                    : "No warning cues matched current filter settings.",
                DeletedExistingFiles: deletedAny);
        }

        string targetDir = ResolveWritableOutputDirectory(mediaDir, config.FallbackOutputDirectory, out string? storageNote);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return new SubtitleGenerationOutcome(null, null, false, storageNote);
        }

        string? standalonePath = null;
        string? mergedPath = null;
        bool usedEmbedded = false;
        bool deletedStale = false;

        string standaloneOutPath = Path.Combine(targetDir, $"{baseFileName}.{lang}.{standaloneTag}.srt");
        string mergedOutPath = Path.Combine(targetDir, $"{baseFileName}.{lang}.{mergedTag}.srt");

        // 1. Standalone warning-only SRT track
        if (config.GenerateStandaloneSubtitle)
        {
            string srt = FormatSrt(warningCues);
            await File.WriteAllTextAsync(standaloneOutPath, srt, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            standalonePath = standaloneOutPath;
        }
        else
        {
            deletedStale |= TryDeleteFile(standaloneOutPath);
        }

        // 2. Merged SRT track (existing subtitles + jumpscare warnings)
        if (config.GenerateMergedSubtitle)
        {
            string? existingSrtContent = null;
            string? externalSrtPath = FindExistingExternalSrt(mediaDir, baseFileName, lang, standaloneTag, mergedTag);

            if (externalSrtPath is not null)
            {
                existingSrtContent = await File.ReadAllTextAsync(externalSrtPath, cancellationToken).ConfigureAwait(false);
            }
            else if (config.ExtractEmbeddedSubtitlesForMerge)
            {
                existingSrtContent = await TryExtractEmbeddedSubtitleAsSrtAsync(item, lang, cancellationToken).ConfigureAwait(false);
                usedEmbedded = !string.IsNullOrWhiteSpace(existingSrtContent);
            }

            if (!string.IsNullOrWhiteSpace(existingSrtContent))
            {
                List<SrtCue> dialogueCues = ParseSrt(existingSrtContent);
                if (dialogueCues.Count > 0)
                {
                    List<SrtCue> mergedCues = MergeCues(dialogueCues, warningCues);
                    await File.WriteAllTextAsync(mergedOutPath, FormatSrt(mergedCues), Utf8NoBom, cancellationToken).ConfigureAwait(false);
                    mergedPath = mergedOutPath;
                }
            }
        }
        else
        {
            deletedStale |= TryDeleteFile(mergedOutPath);
        }

        return new SubtitleGenerationOutcome(standalonePath, mergedPath, usedEmbedded, storageNote, DeletedExistingFiles: deletedStale);
    }

    public static List<SrtCue> BuildWarningCues(
        JumpscareLookupResult lookup,
        PluginConfiguration config,
        TimeSpan? mediaDuration)
    {
        int leadSeconds = Math.Clamp(config.LeadTimeSeconds, 2, 15);
        bool lookupIsEstimated = lookup.Source == JumpscareSource.AudioAnalysis;
        string defaultBadge = (lookupIsEstimated && config.DistinguishEstimatedWarnings) ? "[~]" : "[!]";

        var filtered = lookup.Events
            .Where(e => e.Enabled)
            .Where(e => !config.MajorScaresOnly ||
                        e.Severity == JumpscareSeverity.Major ||
                        e.Source == JumpscareSource.ManualCustom ||
                        e.IsExplicitlyEnabled)
            .OrderBy(e => e.Timestamp)
            .ToList();

        if (filtered.Count == 0)
        {
            return [];
        }

        var rawCues = new List<SrtCue>();

        // Optional non-intrusive drift warning if media duration differs > 3 min from database runtime
        if (lookup.ExpectedRuntimeMinutes.HasValue && mediaDuration.HasValue)
        {
            double diffMinutes = Math.Abs(mediaDuration.Value.TotalMinutes - lookup.ExpectedRuntimeMinutes.Value);
            if (diffMinutes >= 3.0)
            {
                rawCues.Add(new SrtCue
                {
                    Start = TimeSpan.FromSeconds(8),
                    End = TimeSpan.FromSeconds(14),
                    Text = $"{defaultBadge} Note: File runtime differs from jumpscare DB (~{Math.Round(diffMinutes)}m); timings may be offset."
                });
            }
        }

        for (int i = 0; i < filtered.Count; i++)
        {
            JumpscareEvent ev = filtered[i];
            TimeSpan scareTime = ev.Timestamp;
            if (scareTime < TimeSpan.FromSeconds(1))
            {
                // Skip bogus 00:00:00 entries
                continue;
            }

            JumpscareSource eventSource = ev.Source != JumpscareSource.None ? ev.Source : lookup.Source;
            bool isEstimated = eventSource == JumpscareSource.AudioAnalysis;
            string badge = (isEstimated && config.DistinguishEstimatedWarnings) ? "[~]" : "[!]";

            string label = ev.Severity == JumpscareSeverity.Major
                ? (isEstimated && config.DistinguishEstimatedWarnings ? "MAJOR AUDIO SPIKE / SCARE" : "MAJOR JUMPSCARE")
                : (isEstimated && config.DistinguishEstimatedWarnings ? "Loud spike / scare" : "Jumpscare");

            string? customPrompt = !string.IsNullOrWhiteSpace(ev.CustomPrompt)
                ? ev.CustomPrompt.Trim()
                : null;

            string? descLine = customPrompt is null && config.IncludeDescriptionInWarning && !string.IsNullOrWhiteSpace(ev.Description)
                ? $"({ev.Description.Trim()})"
                : null;

            string? extraLine = customPrompt ?? descLine;

            TimeSpan windowStart = scareTime - TimeSpan.FromSeconds(leadSeconds);
            if (windowStart < TimeSpan.Zero)
            {
                windowStart = TimeSpan.Zero;
            }

            // Prevent colliding with the previous scare's "NOW" cue
            if (rawCues.Count > 0 && windowStart < rawCues[^1].End)
            {
                windowStart = rawCues[^1].End;
            }

            if (config.UseLiveCountdown)
            {
                int remainingWholeSeconds = (int)Math.Ceiling((scareTime - windowStart).TotalSeconds);
                for (int sec = remainingWholeSeconds; sec >= 1; sec--)
                {
                    TimeSpan stepStart = scareTime - TimeSpan.FromSeconds(sec);
                    TimeSpan stepEnd = scareTime - TimeSpan.FromSeconds(sec - 1);
                    if (stepStart < windowStart)
                    {
                        stepStart = windowStart;
                    }

                    if (stepEnd <= stepStart)
                    {
                        continue;
                    }

                    string text = $"{badge} {label} in {sec}...";
                    if (extraLine is not null)
                    {
                        text = $"{text}\n{extraLine}";
                    }

                    rawCues.Add(new SrtCue { Start = stepStart, End = stepEnd, Text = text });
                }

                // Brief cue right at the moment of the scare
                TimeSpan nowEnd = scareTime + TimeSpan.FromMilliseconds(1500);
                if (i + 1 < filtered.Count)
                {
                    TimeSpan nextStart = filtered[i + 1].Timestamp - TimeSpan.FromSeconds(leadSeconds);
                    if (nextStart > scareTime && nowEnd > nextStart)
                    {
                        nowEnd = nextStart;
                    }
                }

                string nowText = $"{badge} {label} NOW";
                if (customPrompt is not null)
                {
                    nowText = $"{nowText}\n{customPrompt}";
                }

                rawCues.Add(new SrtCue
                {
                    Start = scareTime,
                    End = nowEnd,
                    Text = nowText
                });
            }
            else
            {
                TimeSpan bannerEnd = scareTime + TimeSpan.FromSeconds(1);
                if (i + 1 < filtered.Count)
                {
                    TimeSpan nextStart = filtered[i + 1].Timestamp - TimeSpan.FromSeconds(leadSeconds);
                    if (nextStart > windowStart && bannerEnd > nextStart)
                    {
                        bannerEnd = nextStart;
                    }
                }

                string text = $"{badge} {label} coming up!";
                if (extraLine is not null)
                {
                    text = $"{text}\n{extraLine}";
                }

                rawCues.Add(new SrtCue
                {
                    Start = windowStart,
                    End = bannerEnd,
                    Text = text
                });
            }
        }

        return rawCues;
    }

    private static bool TryDeleteExistingSidecars(
        string mediaDir,
        string fallbackDir,
        string baseFileName,
        string lang,
        string standaloneTag,
        string mergedTag)
    {
        bool deleted = false;
        string standaloneName = $"{baseFileName}.{lang}.{standaloneTag}.srt";
        string mergedName = $"{baseFileName}.{lang}.{mergedTag}.srt";

        deleted |= TryDeleteFile(Path.Combine(mediaDir, standaloneName));
        deleted |= TryDeleteFile(Path.Combine(mediaDir, mergedName));

        if (!string.IsNullOrWhiteSpace(fallbackDir) &&
            !string.Equals(mediaDir, fallbackDir, StringComparison.OrdinalIgnoreCase))
        {
            deleted |= TryDeleteFile(Path.Combine(fallbackDir, standaloneName));
            deleted |= TryDeleteFile(Path.Combine(fallbackDir, mergedName));
        }

        return deleted;
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
            // Ignore cleanup failure on read-only paths.
        }

        return false;
    }

    /// <summary>
    /// Merges dialogue cues and warning cues into a strictly sequential, non-overlapping SRT timeline.
    /// When both are active simultaneously, the jumpscare warning appears on top above the dialogue.
    /// </summary>
    public static List<SrtCue> MergeCues(IReadOnlyList<SrtCue> dialogueCues, IReadOnlyList<SrtCue> warningCues)
    {
        if (dialogueCues.Count == 0)
        {
            return warningCues.OrderBy(c => c.Start).ToList();
        }

        if (warningCues.Count == 0)
        {
            return dialogueCues.OrderBy(c => c.Start).ToList();
        }

        var boundaries = new SortedSet<TimeSpan>();
        foreach (SrtCue c in dialogueCues)
        {
            if (c.End > c.Start)
            {
                boundaries.Add(c.Start);
                boundaries.Add(c.End);
            }
        }

        foreach (SrtCue c in warningCues)
        {
            if (c.End > c.Start)
            {
                boundaries.Add(c.Start);
                boundaries.Add(c.End);
            }
        }

        var sortedTimes = boundaries.ToList();
        var merged = new List<SrtCue>(dialogueCues.Count + warningCues.Count);

        for (int i = 0; i < sortedTimes.Count - 1; i++)
        {
            TimeSpan segStart = sortedTimes[i];
            TimeSpan segEnd = sortedTimes[i + 1];
            if (segEnd - segStart < TimeSpan.FromMilliseconds(20))
            {
                continue;
            }

            // Midpoint membership test cleanly selects cues covering [segStart, segEnd]
            TimeSpan mid = segStart + TimeSpan.FromTicks((segEnd - segStart).Ticks / 2);

            var activeLines = new List<string>(3);

            foreach (SrtCue w in warningCues)
            {
                if (w.Start <= mid && mid < w.End && !string.IsNullOrWhiteSpace(w.Text))
                {
                    activeLines.Add(w.Text.Trim());
                }
            }

            foreach (SrtCue d in dialogueCues)
            {
                if (d.Start <= mid && mid < d.End && !string.IsNullOrWhiteSpace(d.Text))
                {
                    activeLines.Add(d.Text.Trim());
                }
            }

            if (activeLines.Count == 0)
            {
                continue;
            }

            string combinedText = string.Join("\n", activeLines);

            // Coalesce contiguous segments with identical text
            if (merged.Count > 0 &&
                merged[^1].End == segStart &&
                string.Equals(merged[^1].Text, combinedText, StringComparison.Ordinal))
            {
                merged[^1].End = segEnd;
            }
            else
            {
                merged.Add(new SrtCue
                {
                    Start = segStart,
                    End = segEnd,
                    Text = combinedText
                });
            }
        }

        return merged;
    }

    public static List<SrtCue> ParseSrt(string content)
    {
        var cues = new List<SrtCue>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return cues;
        }

        // Strip BOM and normalize line endings
        string normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        int idx = 0;
        while (idx < lines.Length)
        {
            // Skip blank lines and optional numeric cue index
            while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx]))
            {
                idx++;
            }

            if (idx >= lines.Length)
            {
                break;
            }

            Match timeMatch = SrtTimestampRangeRegex().Match(lines[idx]);
            if (!timeMatch.Success && idx + 1 < lines.Length)
            {
                // Skip cue index line
                idx++;
                timeMatch = SrtTimestampRangeRegex().Match(lines[idx]);
            }

            if (!timeMatch.Success)
            {
                idx++;
                continue;
            }

            TimeSpan start = ParseSrtTimestamp(timeMatch.Groups["s"].Value);
            TimeSpan end = ParseSrtTimestamp(timeMatch.Groups["e"].Value);
            idx++;

            var textLines = new List<string>();
            while (idx < lines.Length && !string.IsNullOrWhiteSpace(lines[idx]))
            {
                textLines.Add(lines[idx]);
                idx++;
            }

            if (end > start && textLines.Count > 0)
            {
                cues.Add(new SrtCue
                {
                    Start = start,
                    End = end,
                    Text = string.Join("\n", textLines)
                });
            }
        }

        return cues;
    }

    public static string FormatSrt(IReadOnlyList<SrtCue> cues)
    {
        var sb = new StringBuilder(cues.Count * 80);
        int number = 1;
        foreach (SrtCue cue in cues)
        {
            if (cue.End <= cue.Start || string.IsNullOrWhiteSpace(cue.Text))
            {
                continue;
            }

            sb.Append(number++).Append('\n');
            sb.Append(FormatSrtTimestamp(cue.Start))
              .Append(" --> ")
              .Append(FormatSrtTimestamp(cue.End))
              .Append('\n');
            sb.Append(cue.Text.Replace("\r\n", "\n").Trim()).Append("\n\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Extracts jumpscare timestamps, severities, and optional descriptions back out of a previously
    /// generated .Jumpscare-Warnings.srt or .Jumpscare-Merged.srt file so v1.0.0.0 cache entries
    /// can be backfilled instantaneously without re-running FFmpeg or web lookups.
    /// </summary>
    public static List<JumpscareEvent> ExtractEventsFromGeneratedSrt(
        string srtContent,
        JumpscareSource fallbackSource,
        int leadTimeSeconds = 5)
    {
        List<SrtCue> cues = ParseSrt(srtContent);
        if (cues.Count == 0)
        {
            return [];
        }

        int clampedLead = Math.Clamp(leadTimeSeconds, 2, 15);
        var events = new List<JumpscareEvent>();

        for (int i = 0; i < cues.Count; i++)
        {
            SrtCue cue = cues[i];
            string[] lines = cue.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0)
            {
                continue;
            }

            string header = lines[0];
            bool hasWarningBadge = header.StartsWith("[!]", StringComparison.Ordinal) ||
                                   header.StartsWith("[~]", StringComparison.Ordinal);
            if (!hasWarningBadge || header.Contains("Note: File runtime differs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool isNowCue = header.EndsWith(" NOW", StringComparison.Ordinal);
            bool isStaticBanner = header.EndsWith(" coming up!", StringComparison.Ordinal);
            if (!isNowCue && !isStaticBanner)
            {
                continue;
            }

            TimeSpan scareTime;
            if (isNowCue)
            {
                scareTime = cue.Start;
                // Deduplicate contiguous merged-SRT segments that split a single 1.5s NOW cue across dialogue
                if (events.Count > 0 && Math.Abs((scareTime - events[^1].Timestamp).TotalSeconds) < 2.0)
                {
                    continue;
                }
            }
            else
            {
                double cueDur = (cue.End - cue.Start).TotalSeconds;
                scareTime = cueDur >= clampedLead + 0.8
                    ? cue.End - TimeSpan.FromSeconds(1)
                    : cue.Start + TimeSpan.FromSeconds(clampedLead);

                if (scareTime < TimeSpan.FromSeconds(1))
                {
                    scareTime = cue.Start;
                }

                if (events.Count > 0 && Math.Abs((scareTime - events[^1].Timestamp).TotalSeconds) < clampedLead + 2.0)
                {
                    continue;
                }
            }

            JumpscareSeverity severity = header.Contains("MAJOR ", StringComparison.OrdinalIgnoreCase)
                ? JumpscareSeverity.Major
                : JumpscareSeverity.Minor;

            JumpscareSource source = fallbackSource != JumpscareSource.None
                ? fallbackSource
                : (header.StartsWith("[~]", StringComparison.Ordinal) ||
                   header.Contains("AUDIO SPIKE", StringComparison.OrdinalIgnoreCase) ||
                   header.Contains("Loud spike", StringComparison.OrdinalIgnoreCase)
                    ? JumpscareSource.AudioAnalysis
                    : JumpscareSource.WhenJumpScare);

            string? description = null;
            if (isStaticBanner && lines.Length > 1 && lines[1].StartsWith('(') && lines[1].EndsWith(')') && lines[1].Length > 2)
            {
                description = lines[1][1..^1].Trim();
            }
            else if (isNowCue && i > 0)
            {
                string[] prevLines = cues[i - 1].Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (prevLines.Length > 1 &&
                    prevLines[0].Contains(" in 1...", StringComparison.Ordinal) &&
                    prevLines[1].StartsWith('(') &&
                    prevLines[1].EndsWith(')') &&
                    prevLines[1].Length > 2)
                {
                    description = prevLines[1][1..^1].Trim();
                }
            }

            events.Add(new JumpscareEvent
            {
                Id = JumpscareEvent.CreateScannedId(source, scareTime),
                Timestamp = scareTime,
                Source = source,
                Severity = severity,
                Description = description,
                Enabled = true
            });
        }

        events.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return events;
    }

    public static List<string> ResolveCandidateGeneratedSrtPaths(
        string mediaPath,
        PluginConfiguration config,
        ScanCacheEntry? cached)
    {
        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                candidates.Add(path);
            }
        }

        string? mediaDir = Path.GetDirectoryName(mediaPath);
        string baseFileName = Path.GetFileNameWithoutExtension(mediaPath);
        string lang = SanitizeTag(config.SubtitleLanguage, "en").ToLowerInvariant();
        string standaloneTag = SanitizeTag(config.StandaloneTrackTag, "Jumpscare-Warnings");
        string mergedTag = SanitizeTag(config.MergedTrackTag, "Jumpscare-Merged");

        // Prefer standalone warning SRT first, then merged SRT
        AddIfValid(cached?.StandaloneSubtitlePath);
        if (!string.IsNullOrWhiteSpace(mediaDir) && !string.IsNullOrWhiteSpace(baseFileName))
        {
            AddIfValid(Path.Combine(mediaDir, $"{baseFileName}.{lang}.{standaloneTag}.srt"));
            if (!string.IsNullOrWhiteSpace(config.FallbackOutputDirectory))
            {
                AddIfValid(Path.Combine(config.FallbackOutputDirectory, $"{baseFileName}.{lang}.{standaloneTag}.srt"));
            }
        }

        AddIfValid(cached?.MergedSubtitlePath);
        if (!string.IsNullOrWhiteSpace(mediaDir) && !string.IsNullOrWhiteSpace(baseFileName))
        {
            AddIfValid(Path.Combine(mediaDir, $"{baseFileName}.{lang}.{mergedTag}.srt"));
            if (!string.IsNullOrWhiteSpace(config.FallbackOutputDirectory))
            {
                AddIfValid(Path.Combine(config.FallbackOutputDirectory, $"{baseFileName}.{lang}.{mergedTag}.srt"));
            }
        }

        return candidates;
    }

    private static string? FindExistingExternalSrt(
        string mediaDir,
        string baseFileName,
        string lang,
        string standaloneTag,
        string mergedTag)
    {
        if (!Directory.Exists(mediaDir))
        {
            return null;
        }

        string[] aliases = GetLanguageAliases(lang);
        var candidates = Directory.EnumerateFiles(mediaDir, "*.srt", SearchOption.TopDirectoryOnly)
            .Where(path =>
            {
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (!fileName.StartsWith(baseFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Never merge with our own generated files
                if (fileName.Contains(standaloneTag, StringComparison.OrdinalIgnoreCase) ||
                    fileName.Contains(mergedTag, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Exact match (e.g. Movie.srt) or dot-separated suffix (Movie.en.srt, Movie.en.sdh.srt)
                if (fileName.Length == baseFileName.Length)
                {
                    return true;
                }

                if (fileName[baseFileName.Length] != '.')
                {
                    return false;
                }

                string suffix = fileName[(baseFileName.Length + 1)..];
                string[] parts = suffix.Split('.', StringSplitOptions.RemoveEmptyEntries);
                return parts.Any(p => aliases.Contains(p, StringComparer.OrdinalIgnoreCase));
            })
            .OrderBy(path =>
            {
                // Prefer non-forced, non-SDH, default English SRT first
                string name = Path.GetFileName(path);
                int score = 0;
                if (name.Contains("forced", StringComparison.OrdinalIgnoreCase)) score += 10;
                if (name.Contains("sdh", StringComparison.OrdinalIgnoreCase) || name.Contains("hi", StringComparison.OrdinalIgnoreCase)) score += 2;
                if (name.Contains("default", StringComparison.OrdinalIgnoreCase)) score -= 3;
                return score;
            })
            .ToList();

        return candidates.FirstOrDefault();
    }

    private async Task<string?> TryExtractEmbeddedSubtitleAsSrtAsync(
        BaseItem item,
        string lang,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MediaStream>? streams = item.GetMediaStreams();
        if (streams is null || streams.Count == 0)
        {
            return null;
        }

        string[] aliases = GetLanguageAliases(lang);
        MediaStream? chosen = streams
            .Where(s =>
                s.Type == MediaStreamType.Subtitle &&
                !s.IsExternal &&
                !string.IsNullOrWhiteSpace(s.Codec) &&
                TextSubtitleCodecs.Contains(s.Codec) &&
                (string.IsNullOrWhiteSpace(s.Language) || aliases.Contains(s.Language, StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(s.Language) && aliases.Contains(s.Language, StringComparer.OrdinalIgnoreCase))
            .ThenBy(s => s.IsForced)
            .ThenByDescending(s => s.IsDefault)
            .ThenBy(s => s.IsHearingImpaired)
            .FirstOrDefault();

        if (chosen is null)
        {
            return null;
        }

        string ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(item.Path);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add($"0:{chosen.Index}");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("srt");
        startInfo.ArgumentList.Add("pipe:1");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string extracted = await stdoutTask.ConfigureAwait(false);
            string err = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(extracted))
            {
                _logger.LogDebug("Embedded subtitle extraction skipped/failed for '{Name}' (stream 0:{Idx}): {Err}", item.Name, chosen.Index, err.Trim());
                return null;
            }

            return extracted;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not extract embedded subtitle from '{Path}'.", item.Path);
            return null;
        }
    }

    private string ResolveWritableOutputDirectory(string mediaDir, string fallbackDir, out string? note)
    {
        note = null;
        if (CanWriteToDirectory(mediaDir))
        {
            return mediaDir;
        }

        if (!string.IsNullOrWhiteSpace(fallbackDir))
        {
            try
            {
                Directory.CreateDirectory(fallbackDir);
                if (CanWriteToDirectory(fallbackDir))
                {
                    note = $"Media directory '{mediaDir}' is read-only; wrote SRT to fallback '{fallbackDir}'.";
                    _logger.LogWarning("{Note}", note);
                    return fallbackDir;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Fallback output directory '{Dir}' is not writable.", fallbackDir);
            }
        }

        note = $"Cannot write sidecar .srt into '{mediaDir}' (read-only or permission denied). " +
               "On TrueNAS, ensure Jellyfin's app user (typically UID 568 'apps') has write permissions on the media dataset and the mount is not read-only.";
        _logger.LogError("{Note}", note);
        return string.Empty;
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".jf_jumpscare_write_test_{Guid.NewGuid():N}.tmp");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string[] GetLanguageAliases(string lang)
    {
        if (LanguageAliases.TryGetValue(lang, out string[]? known))
        {
            return known;
        }

        return [lang];
    }

    private static string SanitizeTag(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string cleaned = InvalidTagCharsRegex().Replace(raw.Trim(), "-").Trim('-', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static TimeSpan ParseSrtTimestamp(string raw)
    {
        string normalized = raw.Trim().Replace(',', '.');
        string[] parts = normalized.Split(':');
        int h = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int m = int.Parse(parts[1], CultureInfo.InvariantCulture);
        double s = double.Parse(parts[2], CultureInfo.InvariantCulture);
        return TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(s);
    }

    private static string FormatSrtTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        int totalHours = (int)ts.TotalHours;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{totalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}");
    }

    [GeneratedRegex(@"(?<s>\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<e>\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})")]
    private static partial Regex SrtTimestampRangeRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9\-_]+")]
    private static partial Regex InvalidTagCharsRegex();
}
