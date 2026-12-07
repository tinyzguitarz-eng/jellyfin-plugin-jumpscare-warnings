using System.Buffers.Binary;
using System.Diagnostics;
using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

/// <summary>
/// Local FFmpeg audio-spike fallback detector (v2 — 16 kHz multi-band).
/// Streams mono 16 kHz f32le PCM directly from Jellyfin's bundled FFmpeg (zero temp files, minimal RAM),
/// computes broadband + sub-bass (&lt;220 Hz) + high-frequency (&gt;2.5 kHz) energy per 250ms window,
/// rejects mid-band dialogue spikes and active action sequences, and caches a compact binary profile
/// per item so sensitivity tuning can be re-applied in milliseconds without re-running FFmpeg.
/// </summary>
public sealed class FfmpegAudioDetector
{
    public const int SampleRateHz = 16000;
    public const double WindowDurationSeconds = 0.25;
    private const int SamplesPerWindow = (int)(SampleRateHz * WindowDurationSeconds); // 4000 samples
    private const int BytesPerWindow = SamplesPerWindow * sizeof(float); // 16000 bytes
    private const double SilenceFloorDbfs = -90.0;
    private const double LowPassAlpha = 0.082; // ~220 Hz 1-pole low-pass at 16 kHz
    private const uint ProfileMagic = 0x5057534A; // "JSWP"
    private const int ProfileVersion = 1;

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<FfmpegAudioDetector> _logger;

    public FfmpegAudioDetector(IMediaEncoder mediaEncoder, ILogger<FfmpegAudioDetector> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    public async Task<List<AudioWindowStats>?> GetOrExtractAudioWindowsAsync(
        string mediaPath,
        CancellationToken cancellationToken,
        Guid? itemId = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return null;
        }

        DateTime mediaLastWriteUtc = File.GetLastWriteTimeUtc(mediaPath);
        List<AudioWindowStats>? windows = null;

        if (itemId.HasValue)
        {
            windows = await TryLoadCachedProfileAsync(itemId.Value, mediaLastWriteUtc, cancellationToken).ConfigureAwait(false);
        }

        if (windows is null)
        {
            windows = await ExtractAudioWindowsAsync(mediaPath, cancellationToken).ConfigureAwait(false);
            if (windows is null || windows.Count < 40)
            {
                return null;
            }

            if (itemId.HasValue)
            {
                await SaveCachedProfileAsync(itemId.Value, mediaLastWriteUtc, windows, cancellationToken).ConfigureAwait(false);
            }
        }

        return windows;
    }

    public async Task<JumpscareLookupResult?> DetectAsync(
        string mediaPath,
        PluginConfiguration config,
        CancellationToken cancellationToken,
        Guid? itemId = null)
    {
        List<AudioWindowStats>? windows = await GetOrExtractAudioWindowsAsync(mediaPath, cancellationToken, itemId).ConfigureAwait(false);
        if (windows is null || windows.Count < 40)
        {
            return null;
        }

        List<JumpscareEvent> detected = AnalyzeWindows(
            windows,
            config.AudioSensitivity,
            config.AudioCooldownSeconds,
            config.AudioIgnoreEdgeSeconds,
            config.MaxAudioDetectionsPerHour);

        _logger.LogInformation(
            "FFmpeg audio analysis finished for '{Path}': {Windows} windows -> {Scares} candidate jumpscares (Sensitivity={Sens}).",
            Path.GetFileName(mediaPath),
            windows.Count,
            detected.Count,
            config.AudioSensitivity);

        return new JumpscareLookupResult
        {
            Source = JumpscareSource.AudioAnalysis,
            Events = detected
        };
    }

    private async Task<List<AudioWindowStats>?> ExtractAudioWindowsAsync(
        string mediaPath,
        CancellationToken cancellationToken)
    {
        string ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            _logger.LogWarning("Jellyfin IMediaEncoder.EncoderPath is not configured; cannot run audio fallback.");
            return null;
        }

        var windows = new List<AudioWindowStats>(capacity: 28800); // ~2 hours at 4 windows/sec

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(mediaPath);
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0?");
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add(SampleRateHz.ToString());
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("f32le");
        startInfo.ArgumentList.Add("pipe:1");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start FFmpeg at '{Path}' for audio analysis.", ffmpegPath);
            return null;
        }

        Task<string> stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            Stream stdout = process.StandardOutput.BaseStream;
            byte[] buffer = new byte[BytesPerWindow];
            long windowIndex = 0;
            double lowPassState = 0.0;
            float prevSample = 0f;

            while (true)
            {
                int totalRead = 0;
                while (totalRead < BytesPerWindow)
                {
                    int read = await stdout.ReadAsync(buffer.AsMemory(totalRead, BytesPerWindow - totalRead), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                }

                int sampleCount = totalRead / sizeof(float);
                if (sampleCount == 0)
                {
                    break;
                }

                double sumSq = 0;
                double lowSumSq = 0;
                double highSumSq = 0;
                double peak = 0;

                for (int i = 0; i < sampleCount; i++)
                {
                    float sample = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(i * 4, 4));
                    if (float.IsNaN(sample) || float.IsInfinity(sample))
                    {
                        continue;
                    }

                    double abs = Math.Abs(sample);
                    if (abs > peak)
                    {
                        peak = abs;
                    }

                    sumSq += sample * sample;

                    lowPassState += LowPassAlpha * (sample - lowPassState);
                    lowSumSq += lowPassState * lowPassState;

                    double highDiff = (sample - prevSample) * 0.5;
                    prevSample = sample;
                    highSumSq += highDiff * highDiff;
                }

                double rms = Math.Sqrt(sumSq / sampleCount);
                double lowRms = Math.Sqrt(lowSumSq / sampleCount);
                double highRms = Math.Sqrt(highSumSq / sampleCount);

                windows.Add(new AudioWindowStats
                {
                    StartSeconds = windowIndex * WindowDurationSeconds,
                    DurationSeconds = sampleCount / (double)SampleRateHz,
                    RmsDbfs = ToDbfs(rms),
                    PeakDbfs = ToDbfs(peak),
                    LowBandDbfs = ToDbfs(lowRms),
                    HighBandDbfs = ToDbfs(highRms)
                });

                windowIndex++;

                if (totalRead < BytesPerWindow)
                {
                    break;
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stdErr = await stdErrTask.ConfigureAwait(false);
            if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stdErr))
            {
                _logger.LogWarning("FFmpeg audio analysis exited with code {Code} for '{Path}': {Err}", process.ExitCode, mediaPath, stdErr.Trim());
            }
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        catch (Exception ex)
        {
            TryKill(process);
            _logger.LogWarning(ex, "Error during FFmpeg audio analysis for '{Path}'.", mediaPath);
            return null;
        }

        return windows;
    }

    /// <summary>
    /// Computes multi-band window statistics directly from raw 16 kHz mono float PCM samples.
    /// Useful for deterministic unit testing with synthesized audio waveforms.
    /// </summary>
    public static List<AudioWindowStats> ComputeWindowStatsFromPcm(ReadOnlySpan<float> samples, int sampleRateHz = SampleRateHz)
    {
        int winSamples = Math.Max(1, (int)(sampleRateHz * WindowDurationSeconds));
        var result = new List<AudioWindowStats>((samples.Length / winSamples) + 1);
        double lowPassState = 0.0;
        float prevSample = 0f;
        int windowIndex = 0;

        for (int offset = 0; offset < samples.Length; offset += winSamples)
        {
            int count = Math.Min(winSamples, samples.Length - offset);
            double sumSq = 0;
            double lowSumSq = 0;
            double highSumSq = 0;
            double peak = 0;

            for (int i = 0; i < count; i++)
            {
                float sample = samples[offset + i];
                double abs = Math.Abs(sample);
                if (abs > peak)
                {
                    peak = abs;
                }

                sumSq += sample * sample;

                lowPassState += LowPassAlpha * (sample - lowPassState);
                lowSumSq += lowPassState * lowPassState;

                double highDiff = (sample - prevSample) * 0.5;
                prevSample = sample;
                highSumSq += highDiff * highDiff;
            }

            result.Add(new AudioWindowStats
            {
                StartSeconds = windowIndex * WindowDurationSeconds,
                DurationSeconds = count / (double)sampleRateHz,
                RmsDbfs = ToDbfs(Math.Sqrt(sumSq / count)),
                PeakDbfs = ToDbfs(peak),
                LowBandDbfs = ToDbfs(Math.Sqrt(lowSumSq / count)),
                HighBandDbfs = ToDbfs(Math.Sqrt(highSumSq / count))
            });

            windowIndex++;
        }

        return result;
    }

    public async Task<List<AudioWindowStats>?> TryLoadCachedProfileAsync(
        Guid itemId,
        DateTime expectedMediaLastWriteUtc,
        CancellationToken cancellationToken)
    {
        string? path = GetProfilePath(itemId);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes.Length < 20)
            {
                return null;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
            long savedTicks = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8, 8));
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4));

            if (magic != ProfileMagic || version != ProfileVersion || count < 40)
            {
                return null;
            }

            if (expectedMediaLastWriteUtc != DateTime.MinValue && savedTicks != expectedMediaLastWriteUtc.Ticks)
            {
                return null;
            }

            int expectedLen = 20 + (count * 20);
            if (bytes.Length < expectedLen)
            {
                return null;
            }

            var windows = new List<AudioWindowStats>(count);
            int offset = 20;
            for (int i = 0; i < count; i++)
            {
                float startSec = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset, 4));
                float rms = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset + 4, 4));
                float peak = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset + 8, 4));
                float low = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset + 12, 4));
                float high = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset + 16, 4));
                offset += 20;

                windows.Add(new AudioWindowStats
                {
                    StartSeconds = startSec,
                    DurationSeconds = WindowDurationSeconds,
                    RmsDbfs = rms,
                    PeakDbfs = peak,
                    LowBandDbfs = low,
                    HighBandDbfs = high
                });
            }

            return windows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read cached audio profile for item {ItemId}.", itemId);
            return null;
        }
    }

    public async Task SaveCachedProfileAsync(
        Guid itemId,
        DateTime mediaLastWriteUtc,
        IReadOnlyList<AudioWindowStats> windows,
        CancellationToken cancellationToken)
    {
        string? path = GetProfilePath(itemId);
        if (string.IsNullOrWhiteSpace(path) || windows.Count == 0)
        {
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] bytes = new byte[20 + (windows.Count * 20)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), ProfileMagic);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), ProfileVersion);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), mediaLastWriteUtc.Ticks);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16, 4), windows.Count);

            int offset = 20;
            for (int i = 0; i < windows.Count; i++)
            {
                AudioWindowStats w = windows[i];
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, 4), (float)w.StartSeconds);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 4, 4), (float)w.RmsDbfs);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 8, 4), (float)w.PeakDbfs);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 12, 4), (float)w.LowBandDbfs);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 16, 4), (float)w.HighBandDbfs);
                offset += 20;
            }

            string tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not save cached audio profile for item {ItemId}.", itemId);
        }
    }

    private static string? GetProfilePath(Guid itemId)
    {
        string? dataDir = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return null;
        }

        return Path.Combine(dataDir, "audio-profiles", $"{itemId:N}.bin");
    }

    /// <summary>
    /// Strict horror-jumpscare detector operating on 250ms multi-band audio windows.
    /// Rejects dialogue spikes after short pauses, normal scene transitions, brief pops,
    /// and loud surges inside ongoing action sequences.
    /// </summary>
    public static List<JumpscareEvent> AnalyzeWindows(
        IReadOnlyList<AudioWindowStats> windows,
        AudioSensitivity sensitivity,
        int cooldownSeconds = 25,
        int ignoreEdgeSeconds = 60,
        int maxDetectionsPerHour = 8)
    {
        if (windows.Count < 40)
        {
            return [];
        }

        double totalDurationSeconds = windows[^1].StartSeconds + windows[^1].DurationSeconds;
        double effectiveEdge = totalDurationSeconds > (ignoreEdgeSeconds * 3)
            ? ignoreEdgeSeconds
            : Math.Min(ignoreEdgeSeconds, totalDurationSeconds * 0.08);

        var activeRms = windows
            .Where(w => w.RmsDbfs > -65.0)
            .Select(w => w.RmsDbfs)
            .OrderBy(v => v)
            .ToList();

        if (activeRms.Count < 20)
        {
            return [];
        }

        double p50Rms = Percentile(activeRms, 0.50);
        double p90Rms = Percentile(activeRms, 0.90);
        double p99Rms = Percentile(activeRms, 0.99);

        // Multi-band spectral percentiles (only applied when multi-band data was computed)
        bool hasSpectralBands = windows.Any(w => w.LowBandDbfs > -88.0 || w.HighBandDbfs > -88.0);
        double p98LowBand = SilenceFloorDbfs;
        double p98HighBand = SilenceFloorDbfs;
        if (hasSpectralBands)
        {
            var activeLow = windows.Where(w => w.LowBandDbfs > -75.0).Select(w => w.LowBandDbfs).OrderBy(v => v).ToList();
            var activeHigh = windows.Where(w => w.HighBandDbfs > -75.0).Select(w => w.HighBandDbfs).OrderBy(v => v).ToList();
            if (activeLow.Count >= 20) p98LowBand = Percentile(activeLow, 0.98);
            if (activeHigh.Count >= 20) p98HighBand = Percentile(activeHigh, 0.98);
        }

        // Strict calibrated presets:
        // - minJumpAboveP90Db: surge above the 90th percentile of preceding [-5.0s, -0.75s] (kills dialogue pauses!)
        // - minJumpAboveMedianDb: surge above median of preceding [-5.0s, -0.75s]
        // - minImmediateOnsetDb: sharp onset over preceding 0.5s-0.75s
        // - maxBelowP99Db: must reach top 1% loudness of the entire film
        // - minPeakDbfs: absolute sample peak floor
        // - maxPreP90AboveMedianDb: preceding 4.5s must be genuinely quiet relative to movie median
        // - majorJumpAboveP90Db: threshold for Major classification
        (double minJumpAboveP90Db, double minJumpAboveMedianDb, double minImmediateOnsetDb, double maxBelowP99Db, double minPeakDbfs, double maxPreP90AboveMedianDb, double majorJumpAboveP90Db) = sensitivity switch
        {
            AudioSensitivity.Low => (22.0, 26.0, 18.0, 2.5, -3.5, 3.0, 24.0),
            AudioSensitivity.High => (14.5, 19.0, 12.0, 7.0, -8.5, 7.5, 20.5),
            _ => (18.5, 23.0, 15.0, 4.5, -5.5, 5.0, 23.0) // Medium (Balanced)
        };

        int preLookbackStart = (int)Math.Round(5.0 / WindowDurationSeconds);   // 5.0s back (20 windows)
        int preLookbackEnd = (int)Math.Round(0.75 / WindowDurationSeconds);    // 0.75s back (3 windows)
        int actionLookbackStart = (int)Math.Round(25.0 / WindowDurationSeconds); // 25s back
        int actionLookbackEnd = (int)Math.Round(4.0 / WindowDurationSeconds);    // 4s back

        var candidates = new List<(double TimeSeconds, double Score, bool IsMajor)>();
        var preScratch = new List<double>(preLookbackStart);

        for (int i = preLookbackStart; i < windows.Count - 1; i++)
        {
            AudioWindowStats w = windows[i];
            if (w.StartSeconds < effectiveEdge || w.StartSeconds > totalDurationSeconds - effectiveEdge)
            {
                continue;
            }

            // 1. Must hit near the top 1% loudness of the movie + strong true peak + absolute floor
            if (w.RmsDbfs < p99Rms - maxBelowP99Db || w.PeakDbfs < minPeakDbfs || w.RmsDbfs < -18.0)
            {
                continue;
            }

            // 2. Sustained shock follow-through (rejects single-consonant pops / brief clicks)
            double neighborRms = Math.Max(windows[i + 1].RmsDbfs, windows[i - 1].RmsDbfs);
            if (neighborRms < w.RmsDbfs - 9.0)
            {
                continue;
            }

            // 3. True quiet suspense gate over [-5.0s, -0.75s]: check BOTH median and 90th percentile
            preScratch.Clear();
            for (int j = i - preLookbackStart; j <= i - preLookbackEnd; j++)
            {
                preScratch.Add(windows[j].RmsDbfs);
            }

            preScratch.Sort();
            double preMedian = Percentile(preScratch, 0.50);
            double preP90 = Percentile(preScratch, 0.90);

            if (preP90 > p50Rms + maxPreP90AboveMedianDb)
            {
                continue;
            }

            double jumpAboveP90 = w.RmsDbfs - preP90;
            double jumpAboveMedian = w.RmsDbfs - preMedian;
            if (jumpAboveP90 < minJumpAboveP90Db || jumpAboveMedian < minJumpAboveMedianDb)
            {
                continue;
            }

            // 4. Immediate sharp onset over [-0.75s, -0.50s] (allows 1 straddling transition window at i-1)
            double immediatePre = Math.Max(windows[i - 2].RmsDbfs, windows[i - 3].RmsDbfs);
            double immediateOnset = w.RmsDbfs - immediatePre;
            if (immediateOnset < minImmediateOnsetDb)
            {
                continue;
            }

            // 5. Multi-band dialogue rejection: require real sub-bass impact OR high-frequency stinger/crash
            //    (mid-band-only speech spikes fail both bands compared to cinematic impacts/stingers)
            if (hasSpectralBands)
            {
                bool hasLowImpact = p98LowBand > -70.0 && w.LowBandDbfs >= p98LowBand - 6.0;
                bool hasHighStinger = p98HighBand > -70.0 && w.HighBandDbfs >= p98HighBand - 6.0;
                if (!hasLowImpact && !hasHighStinger)
                {
                    continue;
                }
            }

            // 6. Action-scene volatility gate: reject surges inside an already loud action sequence [-25s, -4s]
            int actStart = Math.Max(0, i - actionLookbackStart);
            int actEnd = Math.Max(actStart, i - actionLookbackEnd);
            int actTotal = actEnd - actStart + 1;
            if (actTotal >= 20)
            {
                int loudActionCount = 0;
                double loudCutoff = Math.Max(p90Rms - 3.0, Math.Max(p50Rms + 10.0, -24.0));
                for (int j = actStart; j <= actEnd; j++)
                {
                    if (windows[j].RmsDbfs >= loudCutoff)
                    {
                        loudActionCount++;
                    }
                }

                if ((double)loudActionCount / actTotal > 0.30)
                {
                    continue;
                }
            }

            // 7. Post-onset sustained-plateau rejection: if [+4.0s, +16.0s] stays pinned near the spike's
            //    own RMS level (>= 65% of windows within 3.5 dB of w.RmsDbfs), it's a smash-cut into a
            //    sustained loud action scene or music cue rather than a transient jumpscare stinger.
            int postStart = i + (int)Math.Round(4.0 / WindowDurationSeconds);
            int postEnd = Math.Min(windows.Count - 1, i + (int)Math.Round(16.0 / WindowDurationSeconds));
            int postTotal = postEnd - postStart + 1;
            if (postTotal >= 20)
            {
                int sustainedCount = 0;
                double plateauCutoff = w.RmsDbfs - 3.5;
                for (int j = postStart; j <= postEnd; j++)
                {
                    if (windows[j].RmsDbfs >= plateauCutoff)
                    {
                        sustainedCount++;
                    }
                }

                if ((double)sustainedCount / postTotal >= 0.65)
                {
                    continue;
                }
            }

            double score = jumpAboveP90 + (0.5 * immediateOnset) + Math.Max(0, w.PeakDbfs + 8.0);
            bool isMajor = jumpAboveP90 >= majorJumpAboveP90Db &&
                           w.PeakDbfs >= -3.5 &&
                           w.RmsDbfs >= p99Rms - 2.0;

            candidates.Add((w.StartSeconds, score, isMajor));
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        // Cluster adjacent detections within cooldownSeconds
        int effectiveCooldown = Math.Max(5, cooldownSeconds);
        var clustered = new List<(double TimeSeconds, double Score, bool IsMajor)>();

        double clusterStart = candidates[0].TimeSeconds;
        double clusterBestScore = candidates[0].Score;
        bool clusterIsMajor = candidates[0].IsMajor;
        double clusterLastTime = candidates[0].TimeSeconds;

        for (int i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.TimeSeconds - clusterLastTime <= effectiveCooldown)
            {
                clusterLastTime = c.TimeSeconds;
                if (c.Score > clusterBestScore)
                {
                    clusterBestScore = c.Score;
                }

                clusterIsMajor |= c.IsMajor;
            }
            else
            {
                clustered.Add((clusterStart, clusterBestScore, clusterIsMajor));
                clusterStart = c.TimeSeconds;
                clusterBestScore = c.Score;
                clusterIsMajor = c.IsMajor;
                clusterLastTime = c.TimeSeconds;
            }
        }

        clustered.Add((clusterStart, clusterBestScore, clusterIsMajor));

        // Cap total detections proportionally to runtime
        double hours = Math.Max(0.5, totalDurationSeconds / 3600.0);
        int maxAllowed = Math.Max(2, (int)Math.Ceiling(hours * Math.Max(2, maxDetectionsPerHour)));
        if (clustered.Count > maxAllowed)
        {
            clustered = clustered
                .OrderByDescending(c => c.Score)
                .Take(maxAllowed)
                .OrderBy(c => c.TimeSeconds)
                .ToList();
        }

        return clustered
            .Select(c => new JumpscareEvent
            {
                Timestamp = TimeSpan.FromSeconds(c.TimeSeconds),
                Severity = c.IsMajor ? JumpscareSeverity.Major : JumpscareSeverity.Minor,
                Confidence = Math.Clamp(c.Score / 48.0, 0.40, 0.99)
            })
            .OrderBy(e => e.Timestamp)
            .ToList();
    }

    /// <summary>
    /// Cross-checks API/database jumpscare timestamps against local 16 kHz audio window statistics (±12s).
    /// Flags a Discrepancy whenever the strongest local audio shock onset is &gt; 1.5s away from the API timestamp.
    /// Silent/visual-only scares with no meaningful audio transient are marked NoAudioSpike (no false shift).
    /// </summary>
    public static void VerifyApiEventsAgainstAudio(
        IReadOnlyList<JumpscareEvent> apiEvents,
        IReadOnlyList<AudioWindowStats> windows)
    {
        const double SearchRadiusSec = 12.0;
        const double MatchToleranceSec = 1.5;

        if (windows.Count < 40 || apiEvents.Count == 0)
        {
            return;
        }

        var activeRms = windows
            .Where(w => w.RmsDbfs > -65.0)
            .Select(w => w.RmsDbfs)
            .OrderBy(v => v)
            .ToList();

        if (activeRms.Count < 20)
        {
            return;
        }

        double p50Rms = Percentile(activeRms, 0.50);
        List<JumpscareEvent> globalSpikes = AnalyzeWindows(
            windows,
            AudioSensitivity.High,
            cooldownSeconds: 8,
            ignoreEdgeSeconds: 10,
            maxDetectionsPerHour: 45);

        var ordered = apiEvents
            .Where(e => e.Source != JumpscareSource.AudioAnalysis && e.Source != JumpscareSource.ManualCustom)
            .OrderBy(e => (e.ApiOriginalTimestamp ?? e.Timestamp).TotalSeconds)
            .ToList();

        var localPreScratch = new List<double>(16);

        for (int k = 0; k < ordered.Count; k++)
        {
            JumpscareEvent ev = ordered[k];
            TimeSpan baseApiTs = ev.ApiOriginalTimestamp ?? ev.Timestamp;
            ev.ApiOriginalTimestamp = baseApiTs;
            double apiSec = baseApiTs.TotalSeconds;

            double minSec = Math.Max(0.5, apiSec - SearchRadiusSec);
            double maxSec = apiSec + SearchRadiusSec;
            if (k > 0)
            {
                double prevApiSec = (ordered[k - 1].ApiOriginalTimestamp ?? ordered[k - 1].Timestamp).TotalSeconds;
                minSec = Math.Max(minSec, ((prevApiSec + apiSec) * 0.5) + 0.25);
            }

            if (k + 1 < ordered.Count)
            {
                double nextApiSec = (ordered[k + 1].ApiOriginalTimestamp ?? ordered[k + 1].Timestamp).TotalSeconds;
                maxSec = Math.Min(maxSec, ((apiSec + nextApiSec) * 0.5) - 0.25);
            }

            double bestNearScore = 0;
            double bestNearTime = apiSec;
            double bestAnyScore = 0;
            double bestAnyTime = apiSec;

            double minRmsFloor = Math.Max(p50Rms + 6.0, -28.0);

            for (int i = 16; i < windows.Count - 1; i++)
            {
                double sec = windows[i].StartSeconds;
                if (sec < minSec)
                {
                    continue;
                }

                if (sec > maxSec)
                {
                    break;
                }

                AudioWindowStats w = windows[i];
                if (w.RmsDbfs < minRmsFloor || w.PeakDbfs < -16.0)
                {
                    continue;
                }

                localPreScratch.Clear();
                for (int j = i - 16; j <= i - 3; j++)
                {
                    localPreScratch.Add(windows[j].RmsDbfs);
                }

                localPreScratch.Sort();
                double localPreMedian = Percentile(localPreScratch, 0.50);
                double jumpDb = w.RmsDbfs - localPreMedian;
                double immOnset = w.RmsDbfs - Math.Min(windows[i - 1].RmsDbfs, windows[i - 2].RmsDbfs);

                if (jumpDb < 8.5 || immOnset < 6.0)
                {
                    continue;
                }

                // Prefer onset start window when the preceding window already began the blast
                double onsetSec = sec;
                if (i > 1 &&
                    (windows[i - 1].RmsDbfs - localPreMedian) >= (jumpDb * 0.6) &&
                    windows[i - 1].PeakDbfs >= -16.0 &&
                    (windows[i - 1].RmsDbfs - windows[i - 2].RmsDbfs) >= 5.0)
                {
                    onsetSec = windows[i - 1].StartSeconds;
                }

                double score = jumpDb + (0.7 * immOnset) + Math.Max(0, w.PeakDbfs + 16.0);
                if (globalSpikes.Any(s => Math.Abs(s.Timestamp.TotalSeconds - onsetSec) <= 0.75))
                {
                    score += 5.0;
                }

                if (score > bestAnyScore)
                {
                    bestAnyScore = score;
                    bestAnyTime = onsetSec;
                }

                if (Math.Abs(onsetSec - apiSec) <= MatchToleranceSec && score > bestNearScore)
                {
                    bestNearScore = score;
                    bestNearTime = onsetSec;
                }
            }

            if (bestAnyScore <= 0)
            {
                ev.AudioVerification = AudioVerificationStatus.NoAudioSpike;
                ev.AudioMatchedTimestamp = null;
                ev.AudioOffsetSeconds = null;
            }
            else if (bestNearScore > 0 &&
                     (Math.Abs(bestAnyTime - apiSec) <= MatchToleranceSec || bestAnyScore < bestNearScore + 4.5))
            {
                ev.AudioVerification = AudioVerificationStatus.VerifiedMatch;
                ev.AudioMatchedTimestamp = TimeSpan.FromSeconds(bestNearTime);
                ev.AudioOffsetSeconds = Math.Round(bestNearTime - apiSec, 2);
            }
            else
            {
                ev.AudioVerification = AudioVerificationStatus.Discrepancy;
                ev.AudioMatchedTimestamp = TimeSpan.FromSeconds(bestAnyTime);
                ev.AudioOffsetSeconds = Math.Round(bestAnyTime - apiSec, 2);
            }
        }
    }

    /// <summary>
    /// Appends FFmpeg-detected jumpscares that are not near any existing API scare timestamp.
    /// </summary>
    public static void MergeSupplementalAudioEvents(
        List<JumpscareEvent> apiEvents,
        IReadOnlyList<JumpscareEvent> audioEvents,
        double minSeparationSeconds = 15.0)
    {
        if (audioEvents.Count == 0)
        {
            return;
        }

        double sep = Math.Max(5.0, minSeparationSeconds);
        bool addedAny = false;

        foreach (JumpscareEvent audioEv in audioEvents)
        {
            double audioSec = audioEv.Timestamp.TotalSeconds;
            bool overlapsExisting = apiEvents.Any(existing =>
            {
                double apiRef = (existing.ApiOriginalTimestamp ?? existing.Timestamp).TotalSeconds;
                double matchedRef = (existing.AudioMatchedTimestamp ?? existing.Timestamp).TotalSeconds;
                return Math.Abs(apiRef - audioSec) <= sep || Math.Abs(matchedRef - audioSec) <= sep;
            });

            if (!overlapsExisting)
            {
                JumpscareEvent copy = audioEv.Clone();
                copy.Source = JumpscareSource.AudioAnalysis;
                copy.Id = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, copy.Timestamp);
                copy.Enabled = true;
                apiEvents.Add(copy);
                addedAny = true;
            }
        }

        if (addedAny)
        {
            apiEvents.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        }
    }

    private static double ToDbfs(double linear)
    {
        return linear > 1e-5 ? Math.Max(20.0 * Math.Log10(linear), SilenceFloorDbfs) : SilenceFloorDbfs;
    }

    private static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return SilenceFloorDbfs;
        }

        int idx = (int)Math.Clamp(Math.Floor(p * (sorted.Count - 1)), 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
