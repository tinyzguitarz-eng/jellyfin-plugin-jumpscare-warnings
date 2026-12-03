using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Jellyfin.Plugin.JumpscareWarnings.Providers;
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
    public void AnalyzeWindows_DetectsQuietToLoudSpike_AndIgnoresSustainedAction()
    {
        // Build a synthetic 20-minute audio timeline (4 windows/sec = 4800 windows)
        var windows = new List<AudioWindowStats>();
        for (int i = 0; i < 4800; i++)
        {
            double sec = i * FfmpegAudioDetector.WindowDurationSeconds;
            double rms = -38.0; // quiet room tone
            double peak = -30.0;

            // 1. Opening logo spike at 15s (should be ignored by 60s edge buffer)
            if (sec >= 15.0 && sec < 15.5)
            {
                rms = -6.0;
                peak = -1.0;
            }
            // 2. Classic jumpscare at 300.0s (5:00) after quiet suspense -> SHOULD DETECT as Major
            else if (sec >= 300.0 && sec < 301.25)
            {
                rms = -8.0;
                peak = -2.0;
            }
            // 3. Sustained loud car chase from 600s to 640s (slow ramp up, stays loud) -> SHOULD NOT SPAM
            else if (sec >= 600.0 && sec < 640.0)
            {
                double ramp = Math.Min(1.0, (sec - 600.0) / 8.0);
                rms = -38.0 + (ramp * 24.0); // gradual 8s swell up to -14 dBFS
                peak = rms + 4.0;
            }
            // 4. Moderate scare at 900.0s (15:00) -> SHOULD DETECT
            else if (sec >= 900.0 && sec < 900.75)
            {
                rms = -12.0;
                peak = -5.0;
            }

            windows.Add(new AudioWindowStats
            {
                StartSeconds = sec,
                DurationSeconds = FfmpegAudioDetector.WindowDurationSeconds,
                RmsDbfs = rms,
                PeakDbfs = peak
            });
        }

        List<JumpscareEvent> detected = FfmpegAudioDetector.AnalyzeWindows(
            windows,
            AudioSensitivity.Medium,
            cooldownSeconds: 15,
            ignoreEdgeSeconds: 60,
            maxDetectionsPerHour: 18);

        Assert.Equal(2, detected.Count);
        Assert.InRange(detected[0].Timestamp.TotalSeconds, 299.5, 300.5);
        Assert.Equal(JumpscareSeverity.Major, detected[0].Severity);
        Assert.InRange(detected[1].Timestamp.TotalSeconds, 899.5, 900.5);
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
}
