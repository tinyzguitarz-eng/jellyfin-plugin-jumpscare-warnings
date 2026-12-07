using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Jellyfin.Plugin.JumpscareWarnings.Providers;
using Jellyfin.Plugin.JumpscareWarnings.Services;
using Jellyfin.Plugin.JumpscareWarnings.Subtitles;
using Xunit;

namespace Jellyfin.Plugin.JumpscareWarnings.Tests;

public sealed class ProviderParsingTests
{
    [Fact]
    public void WhenJumpScare_ParseSitemapXml_ExtractsTmdbAndTitleYear()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
              <url><loc>https://www.whenjumpscare.com/movie/1091-the-thing-1982</loc></url>
              <url><loc>https://www.whenjumpscare.com/movie/6114-bram-stoker-s-dracula-1992</loc></url>
              <url><loc>https://www.whenjumpscare.com/blog/the-five-best-horror-films-of-2026</loc></url>
            </urlset>
            """;

        var (tmdbMap, titleYearMap) = WhenJumpScareProvider.ParseSitemapXml(xml);

        Assert.Equal(2, tmdbMap.Count);
        Assert.Equal("https://www.whenjumpscare.com/movie/1091-the-thing-1982", tmdbMap["1091"]);
        Assert.Equal("https://www.whenjumpscare.com/movie/1091-the-thing-1982", titleYearMap[("the thing", 1982)]);
    }

    [Fact]
    public void WhenJumpScare_ParseMoviePageHtml_ParsesJsonLdScaresAndDuration()
    {
        const string html = """
            <html><head>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Movie","name":"The Thing","duration":"PT1H49M"}
            </script>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"ItemList","itemListElement":[
              {"@type":"ListItem","position":1,"name":"Minor jumpscare at 00:29:39"},
              {"@type":"ListItem","position":2,"name":"Major jumpscare at 01:15:22"}
            ]}
            </script>
            </head></html>
            """;

        JumpscareLookupResult? result = WhenJumpScareProvider.ParseMoviePageHtml(html, "https://example.com");

        Assert.NotNull(result);
        Assert.Equal(JumpscareSource.WhenJumpScare, result.Source);
        Assert.Equal(109, result.ExpectedRuntimeMinutes);
        Assert.Equal(2, result.Events.Count);
        Assert.Equal(new TimeSpan(0, 29, 39), result.Events[0].Timestamp);
        Assert.Equal(JumpscareSeverity.Minor, result.Events[0].Severity);
        Assert.Equal(new TimeSpan(1, 15, 22), result.Events[1].Timestamp);
        Assert.Equal(JumpscareSeverity.Major, result.Events[1].Severity);
    }

    [Fact]
    public void WheresTheJump_ParseMovieListAndPage_ExtractsMajorMinorAndChecksImdb()
    {
        const string listHtml = """
            <table>
              <tr>
                <td><a href="https://wheresthejump.com/jump-scares-in-the-conjuring-2013/">The Conjuring</a></td>
                <td>James Wan</td>
                <td>2013</td>
              </tr>
            </table>
            """;

        var index = WheresTheJumpProvider.ParseMovieListHtml(listHtml);
        Assert.True(index.ContainsKey(("the conjuring", 2013)));

        const string pageHtml = """
            <p><strong>Reviews:</strong> <a href="https://www.imdb.com/title/tt1457767/">IMDb</a></p>
            <p><strong>Runtime:</strong> 112 minutes</p>
            <h3><em>Jump Scare Times</em></h3>
            <p>00:03:36 <span class="spoilerdescription">– A loud bang startles the two girls.</span></p>
            <p><strong>00:40:38 <span class="spoilerdescription">– Hands clap behind Carolyn.</span></strong></p>
            """;

        // Matching IMDb succeeds
        JumpscareLookupResult? ok = WheresTheJumpProvider.ParseMoviePageHtml(pageHtml, null, "tt1457767");
        Assert.NotNull(ok);
        Assert.Equal(112, ok.ExpectedRuntimeMinutes);
        Assert.Equal(2, ok.Events.Count);
        Assert.Equal(JumpscareSeverity.Minor, ok.Events[0].Severity);
        Assert.Equal("A loud bang startles the two girls.", ok.Events[0].Description);
        Assert.Equal(JumpscareSeverity.Major, ok.Events[1].Severity);
        Assert.Equal(new TimeSpan(0, 40, 38), ok.Events[1].Timestamp);

        // Mismatched IMDb rejects false title match
        JumpscareLookupResult? mismatch = WheresTheJumpProvider.ParseMoviePageHtml(pageHtml, null, "tt9999999");
        Assert.Null(mismatch);
    }

    [Fact]
    public void CustomJson_MatchesEpisodeBySeriesSeasonAndEpisode()
    {
        var entries = new List<CustomJsonProvider.CustomMovieEntry>
        {
            new()
            {
                Title = "The Haunting of Hill House",
                Season = 1,
                Episode = 8,
                Scares = [new() { Time = "00:34:12", Severity = "major" }]
            }
        };

        var query = new MediaLookupQuery(
            Title: "Witness Marks",
            Year: 2018,
            TmdbId: null,
            ImdbId: null,
            IsEpisode: true,
            SeriesName: "The Haunting of Hill House",
            SeasonNumber: 1,
            EpisodeNumber: 8);

        CustomJsonProvider.CustomMovieEntry? found = CustomJsonProvider.FindMatch(entries, query);
        Assert.NotNull(found);
        Assert.Single(found.Scares);
    }
}

public sealed class AudioDetectorTests
{
    [Fact]
    public void AnalyzeWindows_DetectsTrueBroadbandJumpscare_AndRejectsDialogueSceneCutsAndAction()
    {
        // Build a synthetic 20-minute multi-band timeline (4 windows/sec = 4800 windows)
        var windows = new List<AudioWindowStats>();
        for (int i = 0; i < 4800; i++)
        {
            double sec = i * FfmpegAudioDetector.WindowDurationSeconds;
            double rms = -42.0;      // quiet suspense room tone
            double peak = -34.0;
            double lowBand = -46.0;
            double highBand = -50.0;

            // 1. Opening logo spike at 15s (ignored by 60s edge buffer)
            if (sec >= 15.0 && sec < 15.75)
            {
                rms = -7.0; peak = -1.0; lowBand = -10.0; highBand = -12.0;
            }
            // 2. Classic horror jumpscare at 300.0s (5:00) after quiet suspense -> SHOULD DETECT as Major
            else if (sec >= 300.0 && sec < 301.25)
            {
                rms = -8.0; peak = -1.5; lowBand = -11.0; highBand = -12.0;
            }
            // 3. Active dialogue scene (420s-440s) with 2s pauses + sudden shouted line at 434s -> MUST REJECT
            else if ((sec >= 420.0 && sec < 423.0) || (sec >= 426.0 && sec < 429.0) || (sec >= 431.0 && sec < 432.0))
            {
                rms = -22.0; peak = -12.0; lowBand = -40.0; highBand = -38.0;
            }
            else if (sec >= 434.0 && sec < 435.0)
            {
                // Shouted dialogue line: strong mid-band RMS & peak, weak sub-bass & weak high stinger
                rms = -11.0; peak = -4.0; lowBand = -34.0; highBand = -32.0;
            }
            // 4. Normal scene transition at 540s (quiet room -> normal street/music) -> MUST REJECT
            else if (sec >= 540.0 && sec < 560.0)
            {
                rms = -20.0; peak = -10.0; lowBand = -24.0; highBand = -28.0;
            }
            // 5. Active action shootout (650s-672s), brief 4s lull, then explosion at 678s -> MUST REJECT (action volatility)
            else if (sec >= 650.0 && sec < 672.0)
            {
                rms = -12.0; peak = -3.0; lowBand = -14.0; highBand = -16.0;
            }
            else if (sec >= 678.0 && sec < 679.25)
            {
                rms = -9.0; peak = -2.0; lowBand = -11.0; highBand = -13.0;
            }
            // 6. Real second scare at 900.0s (15:00) after genuine quiet tension -> SHOULD DETECT
            else if (sec >= 900.0 && sec < 901.0)
            {
                rms = -11.0; peak = -4.0; lowBand = -14.0; highBand = -15.0;
            }

            windows.Add(new AudioWindowStats
            {
                StartSeconds = sec,
                DurationSeconds = FfmpegAudioDetector.WindowDurationSeconds,
                RmsDbfs = rms,
                PeakDbfs = peak,
                LowBandDbfs = lowBand,
                HighBandDbfs = highBand
            });
        }

        List<JumpscareEvent> detected = FfmpegAudioDetector.AnalyzeWindows(
            windows,
            AudioSensitivity.Medium,
            cooldownSeconds: 25,
            ignoreEdgeSeconds: 60,
            maxDetectionsPerHour: 8);

        Assert.Equal(2, detected.Count);
        Assert.InRange(detected[0].Timestamp.TotalSeconds, 299.5, 300.5);
        Assert.Equal(JumpscareSeverity.Major, detected[0].Severity);
        Assert.InRange(detected[1].Timestamp.TotalSeconds, 899.5, 900.5);
    }

    [Fact]
    public void ComputeWindowStatsFromPcm_SeparatesSpeechMidBandFromSubBassAndHighStinger()
    {
        int sr = FfmpegAudioDetector.SampleRateHz;
        int samplesPerWin = (int)(sr * FfmpegAudioDetector.WindowDurationSeconds);

        // 1. Pure 700 Hz speech-band tone
        float[] speechPcm = new float[samplesPerWin];
        for (int i = 0; i < samplesPerWin; i++)
        {
            speechPcm[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 700.0 * i / sr));
        }

        // 2. Sub-bass 80 Hz boom + 5000 Hz shriek stinger
        float[] scarePcm = new float[samplesPerWin];
        for (int i = 0; i < samplesPerWin; i++)
        {
            scarePcm[i] = (float)(0.45 * Math.Sin(2.0 * Math.PI * 80.0 * i / sr) +
                                  0.45 * Math.Sin(2.0 * Math.PI * 5000.0 * i / sr));
        }

        AudioWindowStats speechWin = FfmpegAudioDetector.ComputeWindowStatsFromPcm(speechPcm, sr)[0];
        AudioWindowStats scareWin = FfmpegAudioDetector.ComputeWindowStatsFromPcm(scarePcm, sr)[0];

        Assert.True(scareWin.LowBandDbfs > speechWin.LowBandDbfs + 8.0, "Sub-bass boom should strongly exceed mid-band speech in LowBandDbfs.");
        Assert.True(scareWin.HighBandDbfs > speechWin.HighBandDbfs + 8.0, "High-frequency stinger should strongly exceed mid-band speech in HighBandDbfs.");
    }
}

public sealed class SrtSubtitleServiceTests
{
    [Fact]
    public void BuildWarningCues_CreatesLiveCountdownWithoutOverlaps()
    {
        var lookup = new JumpscareLookupResult
        {
            Source = JumpscareSource.WhenJumpScare,
            ExpectedRuntimeMinutes = 112,
            Events =
            [
                new JumpscareEvent { Timestamp = TimeSpan.FromSeconds(100), Severity = JumpscareSeverity.Major },
                new JumpscareEvent { Timestamp = TimeSpan.FromSeconds(104), Severity = JumpscareSeverity.Minor }
            ]
        };

        var config = new PluginConfiguration
        {
            LeadTimeSeconds = 5,
            UseLiveCountdown = true,
            MajorScaresOnly = false
        };

        List<SrtCue> cues = SrtSubtitleService.BuildWarningCues(lookup, config, TimeSpan.FromMinutes(112));

        Assert.NotEmpty(cues);
        // Verify strictly non-overlapping chronological order
        for (int i = 1; i < cues.Count; i++)
        {
            Assert.True(cues[i].Start >= cues[i - 1].End, $"Cue {i} overlapped previous cue.");
        }

        Assert.Contains(cues, c => c.Text.Contains("[!] MAJOR JUMPSCARE in 5..."));
        Assert.Contains(cues, c => c.Text.Contains("[!] MAJOR JUMPSCARE NOW"));
    }

    [Fact]
    public void MergeCues_SplitsOverlappingDialogueAndWarningCleanly()
    {
        var dialogue = new List<SrtCue>
        {
            new() { Start = TimeSpan.FromSeconds(96), End = TimeSpan.FromSeconds(102), Text = "Hello? Is anybody down there?" }
        };

        var warnings = new List<SrtCue>
        {
            new() { Start = TimeSpan.FromSeconds(98), End = TimeSpan.FromSeconds(99), Text = "[!] Jumpscare in 2..." },
            new() { Start = TimeSpan.FromSeconds(99), End = TimeSpan.FromSeconds(100), Text = "[!] Jumpscare in 1..." }
        };

        List<SrtCue> merged = SrtSubtitleService.MergeCues(dialogue, warnings);

        // Expected segments:
        // [96..98] dialogue only
        // [98..99] warning(2) + dialogue
        // [99..100] warning(1) + dialogue
        // [100..102] dialogue only
        Assert.Equal(4, merged.Count);
        Assert.Equal("Hello? Is anybody down there?", merged[0].Text);
        Assert.Equal("[!] Jumpscare in 2...\nHello? Is anybody down there?", merged[1].Text);
        Assert.Equal("[!] Jumpscare in 1...\nHello? Is anybody down there?", merged[2].Text);
        Assert.Equal("Hello? Is anybody down there?", merged[3].Text);

        for (int i = 1; i < merged.Count; i++)
        {
            Assert.True(merged[i].Start >= merged[i - 1].End);
        }

        // Round-trip through SRT serializer and parser
        string srtText = SrtSubtitleService.FormatSrt(merged);
        List<SrtCue> reparsed = SrtSubtitleService.ParseSrt(srtText);
        Assert.Equal(4, reparsed.Count);
        Assert.Equal(merged[1].Text, reparsed[1].Text);
    }

    [Fact]
    public void BuildWarningCues_RespectsDisabledEventsAndCustomPrompts()
    {
        var lookup = new JumpscareLookupResult
        {
            Source = JumpscareSource.WhenJumpScare,
            Events =
            [
                new JumpscareEvent
                {
                    Id = "scan:WhenJumpScare:100",
                    Timestamp = TimeSpan.FromSeconds(100),
                    Source = JumpscareSource.WhenJumpScare,
                    Severity = JumpscareSeverity.Major,
                    Enabled = false,
                    Description = "Should be skipped"
                },
                new JumpscareEvent
                {
                    Id = "custom:1",
                    Timestamp = TimeSpan.FromSeconds(200),
                    Source = JumpscareSource.ManualCustom,
                    Severity = JumpscareSeverity.Minor,
                    Enabled = true,
                    CustomPrompt = "Spider drops from ceiling!"
                }
            ]
        };

        var config = new PluginConfiguration
        {
            LeadTimeSeconds = 3,
            UseLiveCountdown = true,
            MajorScaresOnly = true,
            IncludeDescriptionInWarning = false
        };

        List<SrtCue> cues = SrtSubtitleService.BuildWarningCues(lookup, config, TimeSpan.FromMinutes(90));

        // Disabled event at 100s must be omitted; ManualCustom Minor event at 200s must be included with its CustomPrompt
        Assert.DoesNotContain(cues, c => c.Start < TimeSpan.FromSeconds(150));
        Assert.Contains(cues, c => c.Text.Contains("in 3...") && c.Text.Contains("Spider drops from ceiling!"));
        Assert.Contains(cues, c => c.Text.Contains("NOW") && c.Text.Contains("Spider drops from ceiling!"));
    }
}

public sealed class OverrideAndTimestampTests
{
    [Fact]
    public void TitleNormalizer_ParsesAndFormatsTimestamps()
    {
        Assert.True(TitleNormalizer.TryParseTimestamp("01:02:03", out TimeSpan ts1));
        Assert.Equal(new TimeSpan(1, 2, 3), ts1);
        Assert.Equal("01:02:03", TitleNormalizer.FormatTimestamp(ts1));

        Assert.True(TitleNormalizer.TryParseTimestamp("14:30", out TimeSpan ts2));
        Assert.Equal(new TimeSpan(0, 14, 30), ts2);

        Assert.True(TitleNormalizer.TryParseTimestamp("95", out TimeSpan ts3));
        Assert.Equal(TimeSpan.FromSeconds(95), ts3);
        Assert.Equal("00:01:35", TitleNormalizer.FormatTimestamp(ts3));
    }

    [Fact]
    public void MergeEffectiveEvents_AppliesDisablesPromptOverridesAndCustomScaresInOrder()
    {
        string id1 = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, TimeSpan.FromSeconds(60));
        string id2 = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, TimeSpan.FromSeconds(300));

        var cacheEntry = new ScanCacheEntry
        {
            Source = JumpscareSource.AudioAnalysis,
            HasStoredEvents = true,
            ScannedEvents =
            [
                new JumpscareEvent { Id = id1, Timestamp = TimeSpan.FromSeconds(60), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Minor },
                new JumpscareEvent { Id = id2, Timestamp = TimeSpan.FromSeconds(300), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Major }
            ]
        };

        var overrideEntry = new ItemOverrideEntry
        {
            DisabledEventIds = [id1],
            EventPromptOverrides = new Dictionary<string, string> { [id2] = "Cover your ears!" },
            CustomEvents =
            [
                new JumpscareEvent
                {
                    Id = "custom:abc",
                    Timestamp = TimeSpan.FromSeconds(180),
                    Source = JumpscareSource.ManualCustom,
                    Severity = JumpscareSeverity.Major,
                    CustomPrompt = "Face in the window",
                    Enabled = true
                }
            ]
        };

        List<JumpscareEvent> merged = JumpscareOverrideService.MergeEffectiveEvents(cacheEntry, overrideEntry);

        Assert.Equal(3, merged.Count);
        Assert.Equal(id1, merged[0].Id);
        Assert.False(merged[0].Enabled);

        Assert.Equal("custom:abc", merged[1].Id);
        Assert.Equal(JumpscareSource.ManualCustom, merged[1].Source);
        Assert.Equal("Face in the window", merged[1].CustomPrompt);
        Assert.True(merged[1].Enabled);

        Assert.Equal(id2, merged[2].Id);
        Assert.True(merged[2].Enabled);
        Assert.Equal("Cover your ears!", merged[2].CustomPrompt);
    }

    [Fact]
    public void ExtractEventsFromGeneratedSrt_RecoversExactTimestampsFromStandaloneAndMergedSrt()
    {
        var lookup = new JumpscareLookupResult
        {
            Source = JumpscareSource.AudioAnalysis,
            ExpectedRuntimeMinutes = 100, // triggers runtime drift notice against 112m mediaDuration
            Events =
            [
                new JumpscareEvent { Timestamp = TimeSpan.FromSeconds(120), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Major, Enabled = true },
                new JumpscareEvent { Timestamp = TimeSpan.FromSeconds(450), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Minor, Enabled = true }
            ]
        };

        var config = new PluginConfiguration
        {
            LeadTimeSeconds = 5,
            UseLiveCountdown = true,
            DistinguishEstimatedWarnings = true
        };

        List<SrtCue> warningCues = SrtSubtitleService.BuildWarningCues(lookup, config, TimeSpan.FromMinutes(112));
        string standaloneSrt = SrtSubtitleService.FormatSrt(warningCues);

        List<JumpscareEvent> fromStandalone = SrtSubtitleService.ExtractEventsFromGeneratedSrt(
            standaloneSrt,
            JumpscareSource.AudioAnalysis,
            config.LeadTimeSeconds);

        Assert.Equal(2, fromStandalone.Count);
        Assert.Equal(TimeSpan.FromSeconds(120), fromStandalone[0].Timestamp);
        Assert.Equal(JumpscareSeverity.Major, fromStandalone[0].Severity);
        Assert.Equal(JumpscareSource.AudioAnalysis, fromStandalone[0].Source);
        Assert.Equal(TimeSpan.FromSeconds(450), fromStandalone[1].Timestamp);
        Assert.Equal(JumpscareSeverity.Minor, fromStandalone[1].Severity);

        // Now merge with dialogue that splits the 1.5s NOW cue at 120s into two segments
        var dialogue = new List<SrtCue>
        {
            new() { Start = TimeSpan.FromSeconds(118), End = TimeSpan.FromSeconds(120.7), Text = "Watch out!" },
            new() { Start = TimeSpan.FromSeconds(120.7), End = TimeSpan.FromSeconds(123), Text = "Run!" }
        };

        string mergedSrt = SrtSubtitleService.FormatSrt(SrtSubtitleService.MergeCues(dialogue, warningCues));
        List<JumpscareEvent> fromMerged = SrtSubtitleService.ExtractEventsFromGeneratedSrt(
            mergedSrt,
            JumpscareSource.None,
            config.LeadTimeSeconds);

        Assert.Equal(2, fromMerged.Count);
        Assert.Equal(TimeSpan.FromSeconds(120), fromMerged[0].Timestamp);
        Assert.Equal(JumpscareSeverity.Major, fromMerged[0].Severity);
        Assert.Equal(JumpscareSource.AudioAnalysis, fromMerged[0].Source);
        Assert.Equal(TimeSpan.FromSeconds(450), fromMerged[1].Timestamp);
        Assert.Equal(JumpscareSeverity.Minor, fromMerged[1].Severity);
    }

    [Fact]
    public void MergeEffectiveEvents_MajorOnlyDisablesMinorsAndDeleteMinorsRemovesThem()
    {
        string minorId1 = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, TimeSpan.FromSeconds(100));
        string minorId2 = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, TimeSpan.FromSeconds(200));
        string majorId = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, TimeSpan.FromSeconds(300));

        var cacheEntry = new ScanCacheEntry
        {
            Source = JumpscareSource.AudioAnalysis,
            HasStoredEvents = true,
            ScannedEvents =
            [
                new JumpscareEvent { Id = minorId1, Timestamp = TimeSpan.FromSeconds(100), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Minor },
                new JumpscareEvent { Id = minorId2, Timestamp = TimeSpan.FromSeconds(200), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Minor },
                new JumpscareEvent { Id = majorId, Timestamp = TimeSpan.FromSeconds(300), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Major }
            ]
        };

        var overrideEntry = new ItemOverrideEntry
        {
            ExplicitlyEnabledEventIds = [minorId2],
            CustomEvents =
            [
                new JumpscareEvent { Id = "custom:1", Timestamp = TimeSpan.FromSeconds(400), Source = JumpscareSource.ManualCustom, Severity = JumpscareSeverity.Minor, Enabled = true }
            ]
        };

        // 1. MajorScaresOnly=true, DeleteMinorScares=false -> keeps minors, disables them unless explicitly enabled
        List<JumpscareEvent> majorOnlyKept = JumpscareOverrideService.MergeEffectiveEvents(
            cacheEntry,
            overrideEntry,
            majorScaresOnly: true,
            deleteMinorScares: false);

        Assert.Equal(4, majorOnlyKept.Count);
        Assert.False(majorOnlyKept[0].Enabled); // minorId1 disabled by default
        Assert.True(majorOnlyKept[1].Enabled);  // minorId2 explicitly enabled
        Assert.True(majorOnlyKept[1].IsExplicitlyEnabled);
        Assert.True(majorOnlyKept[2].Enabled);  // majorId enabled
        Assert.True(majorOnlyKept[3].Enabled);  // ManualCustom preserved

        // Verify explicitly enabled minor + major + custom appear in generated SRT cues, while disabled minorId1 is excluded
        var srtConfig = new PluginConfiguration { MajorScaresOnly = true, LeadTimeSeconds = 3, UseLiveCountdown = true };
        List<SrtCue> cues = SrtSubtitleService.BuildWarningCues(
            new JumpscareLookupResult { Source = JumpscareSource.AudioAnalysis, Events = majorOnlyKept },
            srtConfig,
            TimeSpan.FromMinutes(30));

        Assert.DoesNotContain(cues, c => c.Start >= TimeSpan.FromSeconds(95) && c.Start <= TimeSpan.FromSeconds(102));
        Assert.Contains(cues, c => c.Start == TimeSpan.FromSeconds(200));
        Assert.Contains(cues, c => c.Start == TimeSpan.FromSeconds(300));
        Assert.Contains(cues, c => c.Start == TimeSpan.FromSeconds(400));

        // 2. MajorScaresOnly=true, DeleteMinorScares=true -> omits scanned minor scares completely
        List<JumpscareEvent> minorsDeleted = JumpscareOverrideService.MergeEffectiveEvents(
            cacheEntry,
            overrideEntry,
            majorScaresOnly: true,
            deleteMinorScares: true);

        Assert.Equal(2, minorsDeleted.Count);
        Assert.Equal(majorId, minorsDeleted[0].Id);
        Assert.Equal("custom:1", minorsDeleted[1].Id);
    }

    [Fact]
    public void VerifyApiEventsAgainstAudio_FlagsLateAudioSpikeVerifiesExactMatchAndIgnoresSilentScare()
    {
        // Build 12-minute synthetic audio timeline (4 windows/sec = 2880 windows)
        var windows = new List<AudioWindowStats>(2880);
        for (int i = 0; i < 2880; i++)
        {
            double sec = i * FfmpegAudioDetector.WindowDurationSeconds;
            double rms = -42.0;
            double peak = -34.0;
            double low = -46.0;
            double high = -48.0;

            // Event 1: exact match at 120.25s (API says 120.0s -> within 1.5s tolerance)
            if (sec >= 120.25 && sec < 121.25)
            {
                rms = -9.0; peak = -2.0; low = -12.0; high = -14.0;
            }
            // Event 2: API says 300.0s, actual audio blast hits 3.0s later at 303.0s!
            else if (sec >= 303.0 && sec < 304.25)
            {
                rms = -8.0; peak = -1.5; low = -10.0; high = -12.0;
            }
            // Event 3 at 480.0s: silent visual-only scare (no audio spike anywhere nearby)

            windows.Add(new AudioWindowStats
            {
                StartSeconds = sec,
                DurationSeconds = FfmpegAudioDetector.WindowDurationSeconds,
                RmsDbfs = rms,
                PeakDbfs = peak,
                LowBandDbfs = low,
                HighBandDbfs = high
            });
        }

        var apiEvents = new List<JumpscareEvent>
        {
            new() { Id = "scan:WhenJumpScare:120", Timestamp = TimeSpan.FromSeconds(120), Source = JumpscareSource.WhenJumpScare, Severity = JumpscareSeverity.Major },
            new() { Id = "scan:WhenJumpScare:300", Timestamp = TimeSpan.FromSeconds(300), Source = JumpscareSource.WhenJumpScare, Severity = JumpscareSeverity.Major },
            new() { Id = "scan:WhenJumpScare:480", Timestamp = TimeSpan.FromSeconds(480), Source = JumpscareSource.WhenJumpScare, Severity = JumpscareSeverity.Minor }
        };

        FfmpegAudioDetector.VerifyApiEventsAgainstAudio(apiEvents, windows);

        Assert.Equal(AudioVerificationStatus.VerifiedMatch, apiEvents[0].AudioVerification);
        Assert.Equal(AudioVerificationStatus.Discrepancy, apiEvents[1].AudioVerification);
        Assert.Equal(TimeSpan.FromSeconds(300), apiEvents[1].ApiOriginalTimestamp);
        Assert.Equal(TimeSpan.FromSeconds(303), apiEvents[1].AudioMatchedTimestamp);
        Assert.Equal(3.0, apiEvents[1].AudioOffsetSeconds);
        Assert.Equal(AudioVerificationStatus.NoAudioSpike, apiEvents[2].AudioVerification);

        // Verify MergeEffectiveEvents respects trustFfmpegOverApi false vs true with stable event Id
        var cacheEntry = new ScanCacheEntry { Source = JumpscareSource.WhenJumpScare, HasStoredEvents = true, ScannedEvents = apiEvents };

        List<JumpscareEvent> keepApi = JumpscareOverrideService.MergeEffectiveEvents(cacheEntry, null, trustFfmpegOverApi: false);
        Assert.Equal(TimeSpan.FromSeconds(300), keepApi[1].Timestamp);
        Assert.Equal("scan:WhenJumpScare:300", keepApi[1].Id);

        List<JumpscareEvent> trustFfmpeg = JumpscareOverrideService.MergeEffectiveEvents(cacheEntry, null, trustFfmpegOverApi: true);
        Assert.Equal(TimeSpan.FromSeconds(303), trustFfmpeg[1].Timestamp);
        Assert.Equal("scan:WhenJumpScare:300", trustFfmpeg[1].Id);

        // Verify SRT uses the 303s FFmpeg timestamp when trusted
        List<SrtCue> cues = SrtSubtitleService.BuildWarningCues(
            new JumpscareLookupResult { Source = JumpscareSource.WhenJumpScare, Events = trustFfmpeg },
            new PluginConfiguration { LeadTimeSeconds = 5, UseLiveCountdown = true },
            TimeSpan.FromMinutes(12));
        Assert.Contains(cues, c => c.Start == TimeSpan.FromSeconds(303) && c.Text.Contains("NOW"));
    }

    [Fact]
    public void MergeSupplementalAudioEvents_AddsDistinctSpikesWithoutDuplicatingApiEvents()
    {
        var apiEvents = new List<JumpscareEvent>
        {
            new()
            {
                Id = "scan:WhenJumpScare:300",
                Timestamp = TimeSpan.FromSeconds(300),
                ApiOriginalTimestamp = TimeSpan.FromSeconds(300),
                AudioMatchedTimestamp = TimeSpan.FromSeconds(303),
                Source = JumpscareSource.WhenJumpScare,
                Severity = JumpscareSeverity.Major
            }
        };

        var audioEvents = new List<JumpscareEvent>
        {
            new() { Timestamp = TimeSpan.FromSeconds(303), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Major },
            new() { Timestamp = TimeSpan.FromSeconds(600), Source = JumpscareSource.AudioAnalysis, Severity = JumpscareSeverity.Major }
        };

        FfmpegAudioDetector.MergeSupplementalAudioEvents(apiEvents, audioEvents, minSeparationSeconds: 15.0);

        Assert.Equal(2, apiEvents.Count);
        Assert.Equal(JumpscareSource.WhenJumpScare, apiEvents[0].Source);
        Assert.Equal(JumpscareSource.AudioAnalysis, apiEvents[1].Source);
        Assert.Equal(TimeSpan.FromSeconds(600), apiEvents[1].Timestamp);
    }

    [Fact]
    public void PerEventTimestampPreference_OverridesGlobalTrustFfmpegSettingAndRoundTripsEdits()
    {
        Guid itemId = Guid.NewGuid();
        var ev1 = new JumpscareEvent
        {
            Id = "scan:WhenJumpScare:100",
            Timestamp = TimeSpan.FromSeconds(100),
            ApiOriginalTimestamp = TimeSpan.FromSeconds(100),
            AudioMatchedTimestamp = TimeSpan.FromSeconds(103),
            AudioOffsetSeconds = 3.0,
            AudioVerification = AudioVerificationStatus.Discrepancy,
            Source = JumpscareSource.WhenJumpScare,
            Severity = JumpscareSeverity.Major
        };
        var ev2 = new JumpscareEvent
        {
            Id = "scan:WhenJumpScare:300",
            Timestamp = TimeSpan.FromSeconds(300),
            ApiOriginalTimestamp = TimeSpan.FromSeconds(300),
            AudioMatchedTimestamp = TimeSpan.FromSeconds(297.5),
            AudioOffsetSeconds = -2.5,
            AudioVerification = AudioVerificationStatus.Discrepancy,
            Source = JumpscareSource.WhenJumpScare,
            Severity = JumpscareSeverity.Major
        };
        var ev3 = new JumpscareEvent
        {
            Id = "scan:WhenJumpScare:500",
            Timestamp = TimeSpan.FromSeconds(500),
            ApiOriginalTimestamp = TimeSpan.FromSeconds(500),
            AudioMatchedTimestamp = TimeSpan.FromSeconds(504),
            AudioOffsetSeconds = 4.0,
            AudioVerification = AudioVerificationStatus.Discrepancy,
            Source = JumpscareSource.WhenJumpScare,
            Severity = JumpscareSeverity.Minor
        };

        var scannedEvents = new List<JumpscareEvent> { ev1, ev2, ev3 };
        var cacheEntry = new ScanCacheEntry
        {
            ItemId = itemId,
            Source = JumpscareSource.WhenJumpScare,
            HasStoredEvents = true,
            ScannedEvents = scannedEvents
        };

        var ov = new ItemOverrideEntry { ItemId = itemId };
        JumpscareOverrideService.ApplyEditsToEntry(
            ov,
            [
                new EventEditItem { Id = ev1.Id, Enabled = true, TimestampPreference = "Ffmpeg" },
                new EventEditItem { Id = ev2.Id, Enabled = true, TimestampPreference = "Api" },
                new EventEditItem { Id = ev3.Id, Enabled = true, TimestampPreference = "Default" }
            ],
            scannedEvents,
            majorScaresOnly: false);

        Assert.False(JumpscareOverrideService.IsEntryEmpty(ov));
        Assert.Equal(TimestampPreference.Ffmpeg, ov.EventTimestampPreferences[ev1.Id]);
        Assert.Equal(TimestampPreference.Api, ov.EventTimestampPreferences[ev2.Id]);
        Assert.False(ov.EventTimestampPreferences.ContainsKey(ev3.Id));

        // When global trustFfmpegOverApi is FALSE: ev1 uses FFmpeg (103s), ev2 uses API (300s), ev3 follows default -> API (500s)
        List<JumpscareEvent> whenGlobalApi = JumpscareOverrideService.MergeEffectiveEvents(cacheEntry, ov, trustFfmpegOverApi: false);
        Assert.Equal(TimeSpan.FromSeconds(103), whenGlobalApi[0].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(300), whenGlobalApi[1].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(500), whenGlobalApi[2].Timestamp);

        // When global trustFfmpegOverApi is TRUE: ev1 uses FFmpeg (103s), ev2 STILL uses API (300s), ev3 follows default -> FFmpeg (504s)
        List<JumpscareEvent> whenGlobalFfmpeg = JumpscareOverrideService.MergeEffectiveEvents(cacheEntry, ov, trustFfmpegOverApi: true);
        Assert.Equal(TimeSpan.FromSeconds(103), whenGlobalFfmpeg[0].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(300), whenGlobalFfmpeg[1].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(504), whenGlobalFfmpeg[2].Timestamp);

        // Resetting preferences to Default with no other edits marks the override entry empty for cleanup
        JumpscareOverrideService.ApplyEditsToEntry(
            ov,
            [
                new EventEditItem { Id = ev1.Id, Enabled = true, TimestampPreference = "Default" },
                new EventEditItem { Id = ev2.Id, Enabled = true, TimestampPreference = "Default" }
            ],
            scannedEvents,
            majorScaresOnly: false);

        Assert.True(JumpscareOverrideService.IsEntryEmpty(ov));
    }
}
