using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JumpscareWarnings.Models;

public enum JumpscareSeverity
{
    Minor = 0,
    Major = 1
}

public enum JumpscareSource
{
    None = 0,
    CustomJson = 1,
    WhenJumpScare = 2,
    WheresTheJump = 3,
    AudioAnalysis = 4,
    ManualCustom = 5
}

public static class JumpscareSourceExtensions
{
    public static string ToDisplayName(this JumpscareSource source) => source switch
    {
        JumpscareSource.None => "None",
        JumpscareSource.CustomJson => "custom-jumpscares.json",
        JumpscareSource.WhenJumpScare => "WhenJumpScare.com (TMDB)",
        JumpscareSource.WheresTheJump => "Where's The Jump?",
        JumpscareSource.AudioAnalysis => "FFmpeg Audio Analysis",
        JumpscareSource.ManualCustom => "Manual (Custom)",
        _ => source.ToString()
    };
}

public enum AudioSensitivity
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum AudioVerificationStatus
{
    NotChecked = 0,
    VerifiedMatch = 1,
    Discrepancy = 2,
    NoAudioSpike = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TimestampPreference
{
    Default = 0,
    Api = 1,
    Ffmpeg = 2
}

public sealed class JumpscareEvent
{
    public string Id { get; set; } = string.Empty;

    public TimeSpan Timestamp { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public JumpscareSource Source { get; set; } = JumpscareSource.None;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public JumpscareSeverity Severity { get; set; } = JumpscareSeverity.Minor;

    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public bool IsExplicitlyEnabled { get; set; }

    public string? Description { get; set; }

    public string? CustomPrompt { get; set; }

    public double? Confidence { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AudioVerificationStatus AudioVerification { get; set; } = AudioVerificationStatus.NotChecked;

    public TimeSpan? ApiOriginalTimestamp { get; set; }

    public TimeSpan? AudioMatchedTimestamp { get; set; }

    public double? AudioOffsetSeconds { get; set; }

    public static string CreateScannedId(JumpscareSource source, TimeSpan timestamp)
    {
        return $"scan:{source}:{(long)Math.Round(timestamp.TotalSeconds)}";
    }

    public JumpscareEvent Clone()
    {
        return new JumpscareEvent
        {
            Id = Id,
            Timestamp = Timestamp,
            Source = Source,
            Severity = Severity,
            Enabled = Enabled,
            IsExplicitlyEnabled = IsExplicitlyEnabled,
            Description = Description,
            CustomPrompt = CustomPrompt,
            Confidence = Confidence,
            AudioVerification = AudioVerification,
            ApiOriginalTimestamp = ApiOriginalTimestamp,
            AudioMatchedTimestamp = AudioMatchedTimestamp,
            AudioOffsetSeconds = AudioOffsetSeconds
        };
    }
}

public sealed class JumpscareLookupResult
{
    public JumpscareSource Source { get; set; }

    public List<JumpscareEvent> Events { get; set; } = [];

    public int? ExpectedRuntimeMinutes { get; set; }

    public string? SourceUrl { get; set; }
}

public sealed class SrtCue
{
    public TimeSpan Start { get; set; }

    public TimeSpan End { get; set; }

    public string Text { get; set; } = string.Empty;
}

public sealed class ScanCacheEntry
{
    public Guid ItemId { get; set; }

    public string ItemName { get; set; } = string.Empty;

    public string MediaPath { get; set; } = string.Empty;

    public DateTime MediaLastWriteUtc { get; set; }

    public DateTime ScannedUtc { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public JumpscareSource Source { get; set; }

    public int ScareCount { get; set; }

    public int EnabledScareCount { get; set; }

    public bool HasStoredEvents { get; set; }

    public List<JumpscareEvent> ScannedEvents { get; set; } = [];

    public int? ExpectedRuntimeMinutes { get; set; }

    public string? SourceUrl { get; set; }

    public string? StandaloneSubtitlePath { get; set; }

    public string? MergedSubtitlePath { get; set; }

    public string? StatusMessage { get; set; }
}

public sealed class ScanCacheStats
{
    public int TotalScanned { get; set; }

    public int TotalWithScares { get; set; }

    public int WhenJumpScareMatches { get; set; }

    public int WheresTheJumpMatches { get; set; }

    public int CustomJsonMatches { get; set; }

    public int AudioFallbackMatches { get; set; }

    public int TotalSubtitlesGenerated { get; set; }

    public DateTime? LastScannedUtc { get; set; }
}

public sealed class AudioWindowStats
{
    public double StartSeconds { get; set; }

    public double DurationSeconds { get; set; }

    public double RmsDbfs { get; set; }

    public double PeakDbfs { get; set; }

    public double LowBandDbfs { get; set; } = -90.0;

    public double HighBandDbfs { get; set; } = -90.0;
}

public sealed class ItemOverrideEntry
{
    public Guid ItemId { get; set; }

    public HashSet<string> DisabledEventIds { get; set; } = [];

    public HashSet<string> ExplicitlyEnabledEventIds { get; set; } = [];

    public Dictionary<string, string> EventPromptOverrides { get; set; } = [];

    public Dictionary<string, TimestampPreference> EventTimestampPreferences { get; set; } = [];

    public List<JumpscareEvent> CustomEvents { get; set; } = [];

    public DateTime UpdatedUtc { get; set; }
}
