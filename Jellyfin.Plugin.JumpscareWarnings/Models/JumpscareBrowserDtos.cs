namespace Jellyfin.Plugin.JumpscareWarnings.Models;

public sealed class CatalogResponseDto
{
    public List<CatalogMovieDto> Movies { get; set; } = [];

    public List<CatalogSeriesDto> Series { get; set; } = [];
}

public sealed class CatalogMovieDto
{
    public Guid ItemId { get; set; }

    public string Name { get; set; } = string.Empty;

    public int? Year { get; set; }

    public bool IsScanned { get; set; }

    public bool NeedsEventBackfill { get; set; }

    public string PrimarySource { get; set; } = nameof(JumpscareSource.None);

    public string PrimarySourceDisplay { get; set; } = "None";

    public int TotalScares { get; set; }

    public int EnabledScares { get; set; }

    public int DiscrepancyCount { get; set; }

    public bool HasCustomizations { get; set; }
}

public sealed class CatalogSeriesDto
{
    public string SeriesKey { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int? Year { get; set; }

    public int EpisodeCount { get; set; }

    public int ScannedEpisodeCount { get; set; }

    public int TotalScares { get; set; }

    public int EnabledScares { get; set; }

    public int DiscrepancyCount { get; set; }

    public bool HasCustomizations { get; set; }

    public List<CatalogSeasonDto> Seasons { get; set; } = [];
}

public sealed class CatalogSeasonDto
{
    public int SeasonNumber { get; set; }

    public string Name { get; set; } = string.Empty;

    public int EpisodeCount { get; set; }

    public int TotalScares { get; set; }

    public int EnabledScares { get; set; }

    public int DiscrepancyCount { get; set; }

    public List<CatalogEpisodeDto> Episodes { get; set; } = [];
}

public sealed class CatalogEpisodeDto
{
    public Guid ItemId { get; set; }

    public string Name { get; set; } = string.Empty;

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public bool IsScanned { get; set; }

    public bool NeedsEventBackfill { get; set; }

    public string PrimarySource { get; set; } = nameof(JumpscareSource.None);

    public string PrimarySourceDisplay { get; set; } = "None";

    public int TotalScares { get; set; }

    public int EnabledScares { get; set; }

    public int DiscrepancyCount { get; set; }

    public bool HasCustomizations { get; set; }
}

public sealed class ItemJumpscareDetailDto
{
    public Guid ItemId { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public bool IsEpisode { get; set; }

    public string? SeriesName { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public int? Year { get; set; }

    public double? RuntimeMinutes { get; set; }

    public bool IsScanned { get; set; }

    public bool NeedsEventBackfill { get; set; }

    public DateTime? ScannedUtc { get; set; }

    public string PrimarySource { get; set; } = nameof(JumpscareSource.None);

    public string PrimarySourceDisplay { get; set; } = "None";

    public string? StandaloneSubtitlePath { get; set; }

    public string? MergedSubtitlePath { get; set; }

    public string? StatusMessage { get; set; }

    public int DiscrepancyCount { get; set; }

    public List<JumpscareEventDto> Events { get; set; } = [];
}

public sealed class JumpscareEventDto
{
    public string Id { get; set; } = string.Empty;

    public double TimestampSeconds { get; set; }

    public string FormattedTime { get; set; } = "00:00:00";

    public string Source { get; set; } = nameof(JumpscareSource.None);

    public string SourceDisplay { get; set; } = "None";

    public string Severity { get; set; } = nameof(JumpscareSeverity.Minor);

    public string? Description { get; set; }

    public string? CustomPrompt { get; set; }

    public double? Confidence { get; set; }

    public bool Enabled { get; set; } = true;

    public bool IsCustom { get; set; }

    public string AudioVerification { get; set; } = nameof(AudioVerificationStatus.NotChecked);

    public string? ApiFormattedTime { get; set; }

    public string? AudioFormattedTime { get; set; }

    public double? AudioOffsetSeconds { get; set; }

    public bool UsingFfmpegTimestamp { get; set; }

    public string SelectedTimestampSource { get; set; } = "Api";

    public string TimestampPreference { get; set; } = nameof(Models.TimestampPreference.Default);
}

public sealed class SaveItemEditsRequest
{
    public List<EventEditItem> Events { get; set; } = [];
}

public sealed class EventEditItem
{
    public string Id { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public string? CustomPrompt { get; set; }

    public string? TimestampPreference { get; set; }
}

public sealed class AddCustomJumpscareRequest
{
    public string Timestamp { get; set; } = string.Empty;

    public string Severity { get; set; } = nameof(JumpscareSeverity.Major);

    public string? CustomPrompt { get; set; }
}

public sealed class ScanBatchRequest
{
    public List<Guid> ItemIds { get; set; } = [];
}

public sealed class BatchScanStatusDto
{
    public bool IsRunning { get; set; }

    public int TotalItems { get; set; }

    public int CompletedItems { get; set; }

    public string? CurrentItemName { get; set; }

    public DateTime? StartedUtc { get; set; }

    public DateTime? FinishedUtc { get; set; }
}
