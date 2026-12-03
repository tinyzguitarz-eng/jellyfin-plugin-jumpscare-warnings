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
    AudioAnalysis = 4
}

public enum AudioSensitivity
{
    Low = 0,
    Medium = 1,
    High = 2
}

public sealed class JumpscareEvent
{
    public TimeSpan Timestamp { get; set; }

    public JumpscareSeverity Severity { get; set; } = JumpscareSeverity.Minor;

    public string? Description { get; set; }

    public double? Confidence { get; set; }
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
}
