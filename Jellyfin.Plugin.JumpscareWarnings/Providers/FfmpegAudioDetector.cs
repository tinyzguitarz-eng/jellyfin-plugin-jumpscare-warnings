using System.Buffers.Binary;
using System.Diagnostics;
using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

/// <summary>
/// Local FFmpeg audio-spike fallback detector.
/// Streams mono 4 kHz f32le PCM directly from Jellyfin's bundled FFmpeg (zero temp files, minimal RAM)
/// and detects sudden quiet-to-loud transients characteristic of horror jumpscares.
/// </summary>
public sealed class FfmpegAudioDetector
{
    public const int SampleRateHz = 4000;
    public const double WindowDurationSeconds = 0.25;
    private const int SamplesPerWindow = (int)(SampleRateHz * WindowDurationSeconds); // 1000 samples
    private const int BytesPerWindow = SamplesPerWindow * sizeof(float); // 4000 bytes
    private const double SilenceFloorDbfs = -90.0;

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<FfmpegAudioDetector> _logger;

    public FfmpegAudioDetector(IMediaEncoder mediaEncoder, ILogger<FfmpegAudioDetector> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    public async Task<JumpscareLookupResult?> DetectAsync(
        string mediaPath,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return null;
        }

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
                }

                double rms = Math.Sqrt(sumSq / sampleCount);
                double rmsDbfs = rms > 1e-5 ? 20.0 * Math.Log10(rms) : SilenceFloorDbfs;
                double peakDbfs = peak > 1e-5 ? 20.0 * Math.Log10(peak) : SilenceFloorDbfs;

                windows.Add(new AudioWindowStats
                {
                    StartSeconds = windowIndex * WindowDurationSeconds,
                    DurationSeconds = sampleCount / (double)SampleRateHz,
                    RmsDbfs = Math.Max(rmsDbfs, SilenceFloorDbfs),
                    PeakDbfs = Math.Max(peakDbfs, SilenceFloorDbfs)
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

        if (windows.Count < 40)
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
            "FFmpeg audio analysis finished for '{Path}': {Windows} windows -> {Scares} candidate jumpscares.",
            Path.GetFileName(mediaPath),
            windows.Count,
            detected.Count);

        return new JumpscareLookupResult
        {
            Source = JumpscareSource.AudioAnalysis,
            Events = detected
        };
    }

    /// <summary>
    /// Pure, deterministic quiet-to-loud transient detector operating on 250ms audio window statistics.
    /// </summary>
    public static List<JumpscareEvent> AnalyzeWindows(
        IReadOnlyList<AudioWindowStats> windows,
        AudioSensitivity sensitivity,
        int cooldownSeconds = 15,
        int ignoreEdgeSeconds = 60,
        int maxDetectionsPerHour = 18)
    {
        if (windows.Count == 0)
        {
            return [];
        }

        double totalDurationSeconds = windows[^1].StartSeconds + windows[^1].DurationSeconds;
        double effectiveEdge = totalDurationSeconds > (ignoreEdgeSeconds * 3)
            ? ignoreEdgeSeconds
            : Math.Min(ignoreEdgeSeconds, totalDurationSeconds * 0.08);

        // Compute adaptive movie-wide loudness reference (95th percentile of active non-silent windows)
        var activeRms = windows
            .Where(w => w.RmsDbfs > -65.0)
            .Select(w => w.RmsDbfs)
            .OrderBy(v => v)
            .ToList();

        if (activeRms.Count < 20)
        {
            return [];
        }

        double p95Rms = activeRms[(int)Math.Min(activeRms.Count - 1, activeRms.Count * 0.95)];

        // Sensitivity thresholds:
        // - minJumpAboveBaselineDb: how much louder than the preceding quiet 5s suspense baseline
        // - minImmediateOnsetDb: how sharp the instant spike is over the preceding 0.5s
        // - maxBelowP95Db: spike must reach close to the movie's loudest moments
        // - minPeakDbfs: absolute peak amplitude floor
        // - majorJumpDb: threshold for classifying as Major vs Minor
        (double minJumpAboveBaselineDb, double minImmediateOnsetDb, double maxBelowP95Db, double minPeakDbfs, double majorJumpDb) = sensitivity switch
        {
            AudioSensitivity.Low => (22.0, 14.0, 4.0, -8.0, 27.0),
            AudioSensitivity.High => (15.0, 9.5, 9.0, -14.0, 21.0),
            _ => (18.5, 11.5, 6.5, -11.0, 24.0) // Medium
        };

        int baselineLookbackStart = (int)Math.Round(6.0 / WindowDurationSeconds); // 6.0s back
        int baselineLookbackEnd = (int)Math.Round(0.75 / WindowDurationSeconds);  // 0.75s back
        int onsetLookback = (int)Math.Round(0.5 / WindowDurationSeconds);         // 0.5s back

        var candidates = new List<(double TimeSeconds, double Score, double JumpDb, bool IsMajor)>();
        var baselineScratch = new List<double>(baselineLookbackStart);

        for (int i = baselineLookbackStart; i < windows.Count; i++)
        {
            AudioWindowStats w = windows[i];
            if (w.StartSeconds < effectiveEdge || w.StartSeconds > totalDurationSeconds - effectiveEdge)
            {
                continue;
            }

            // Must actually be a loud moment relative to this movie
            if (w.RmsDbfs < p95Rms - maxBelowP95Db || w.PeakDbfs < minPeakDbfs)
            {
                continue;
            }

            // Preceding quiet context median RMS in [-6.0s, -0.75s]
            baselineScratch.Clear();
            for (int j = i - baselineLookbackStart; j <= i - baselineLookbackEnd; j++)
            {
                baselineScratch.Add(windows[j].RmsDbfs);
            }

            baselineScratch.Sort();
            double baselineMedian = baselineScratch[baselineScratch.Count / 2];

            // Immediate onset over previous 0.5s (minimum of previous 2 windows)
            double prevNear = Math.Min(windows[i - 1].RmsDbfs, windows[Math.Max(0, i - onsetLookback)].RmsDbfs);

            double jumpAboveBaseline = w.RmsDbfs - baselineMedian;
            double immediateOnset = w.RmsDbfs - prevNear;

            if (jumpAboveBaseline >= minJumpAboveBaselineDb && immediateOnset >= minImmediateOnsetDb)
            {
                double score = jumpAboveBaseline + (0.6 * immediateOnset) + Math.Max(0, w.PeakDbfs + 12.0);
                bool isMajor = jumpAboveBaseline >= majorJumpDb && w.PeakDbfs >= -6.0;
                candidates.Add((w.StartSeconds, score, jumpAboveBaseline, isMajor));
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        // Cluster adjacent detections within cooldownSeconds:
        // keep the onset timestamp of the cluster with the highest peak score/severity.
        int effectiveCooldown = Math.Max(3, cooldownSeconds);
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

        // Cap total detections proportionally to runtime so action movies don't get spammed
        double hours = Math.Max(0.5, totalDurationSeconds / 3600.0);
        int maxAllowed = Math.Max(3, (int)Math.Ceiling(hours * Math.Max(3, maxDetectionsPerHour)));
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
                Confidence = Math.Clamp(c.Score / 45.0, 0.35, 0.99)
            })
            .OrderBy(e => e.Timestamp)
            .ToList();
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
