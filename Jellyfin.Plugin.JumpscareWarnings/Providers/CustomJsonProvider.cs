using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

public sealed class CustomJsonProvider : IJumpscareProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly ILogger<CustomJsonProvider> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private DateTime _lastLoadedWriteUtc = DateTime.MinValue;
    private List<CustomMovieEntry> _entries = [];

    public CustomJsonProvider(ILogger<CustomJsonProvider> logger)
    {
        _logger = logger;
    }

    public JumpscareSource Source => JumpscareSource.CustomJson;

    public async Task<JumpscareLookupResult?> LookupAsync(MediaLookupQuery query, CancellationToken cancellationToken)
    {
        string? dataFolder = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return null;
        }

        await EnsureExampleFileAsync(dataFolder, cancellationToken).ConfigureAwait(false);
        string jsonPath = Path.Combine(dataFolder, "custom-jumpscares.json");
        if (!File.Exists(jsonPath))
        {
            return null;
        }

        await ReloadIfChangedAsync(jsonPath, cancellationToken).ConfigureAwait(false);

        CustomMovieEntry? match = FindMatch(_entries, query);
        if (match is null || match.Scares.Count == 0)
        {
            return null;
        }

        var events = new List<JumpscareEvent>();
        foreach (CustomScareEntry scare in match.Scares)
        {
            if (!TitleNormalizer.TryParseTimestamp(scare.Time, out TimeSpan ts))
            {
                continue;
            }

            bool isMajor = string.Equals(scare.Severity, "major", StringComparison.OrdinalIgnoreCase);
            events.Add(new JumpscareEvent
            {
                Timestamp = ts,
                Severity = isMajor ? JumpscareSeverity.Major : JumpscareSeverity.Minor,
                Description = scare.Description
            });
        }

        if (events.Count == 0)
        {
            return null;
        }

        events.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return new JumpscareLookupResult
        {
            Source = JumpscareSource.CustomJson,
            Events = events,
            ExpectedRuntimeMinutes = match.RuntimeMinutes,
            SourceUrl = jsonPath
        };
    }

    public static CustomMovieEntry? FindMatch(IReadOnlyList<CustomMovieEntry> entries, MediaLookupQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.TmdbId))
        {
            CustomMovieEntry? byTmdb = entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.TmdbId) &&
                string.Equals(e.TmdbId.Trim(), query.TmdbId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                MatchesEpisode(e, query));
            if (byTmdb is not null)
            {
                return byTmdb;
            }
        }

        if (!string.IsNullOrWhiteSpace(query.ImdbId))
        {
            CustomMovieEntry? byImdb = entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.ImdbId) &&
                string.Equals(e.ImdbId.Trim(), query.ImdbId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                MatchesEpisode(e, query));
            if (byImdb is not null)
            {
                return byImdb;
            }
        }

        string normTitle = TitleNormalizer.Normalize(query.IsEpisode ? query.SeriesName ?? query.Title : query.Title);
        if (string.IsNullOrEmpty(normTitle))
        {
            return null;
        }

        return entries.FirstOrDefault(e =>
            TitleNormalizer.Normalize(e.Title) == normTitle &&
            (!query.Year.HasValue || !e.Year.HasValue || Math.Abs(query.Year.Value - e.Year.Value) <= 1) &&
            MatchesEpisode(e, query));
    }

    private static bool MatchesEpisode(CustomMovieEntry entry, MediaLookupQuery query)
    {
        if (!query.IsEpisode)
        {
            return !entry.Season.HasValue && !entry.Episode.HasValue;
        }

        return entry.Season == query.SeasonNumber && entry.Episode == query.EpisodeNumber;
    }

    private async Task ReloadIfChangedAsync(string jsonPath, CancellationToken cancellationToken)
    {
        DateTime writeUtc = File.GetLastWriteTimeUtc(jsonPath);
        if (writeUtc <= _lastLoadedWriteUtc)
        {
            return;
        }

        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            writeUtc = File.GetLastWriteTimeUtc(jsonPath);
            if (writeUtc <= _lastLoadedWriteUtc)
            {
                return;
            }

            string json = await File.ReadAllTextAsync(jsonPath, cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<List<CustomMovieEntry>>(json, JsonOptions);
            _entries = parsed ?? [];
            _lastLoadedWriteUtc = writeUtc;
            _logger.LogInformation("Loaded {Count} entries from custom-jumpscares.json", _entries.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse custom-jumpscares.json");
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task EnsureExampleFileAsync(string dataFolder, CancellationToken cancellationToken)
    {
        string examplePath = Path.Combine(dataFolder, "custom-jumpscares.example.json");
        if (File.Exists(examplePath))
        {
            return;
        }

        try
        {
            var example = new List<CustomMovieEntry>
            {
                new()
                {
                    Title = "The Conjuring",
                    Year = 2013,
                    TmdbId = "138843",
                    ImdbId = "tt1457767",
                    RuntimeMinutes = 112,
                    Scares =
                    [
                        new() { Time = "00:40:38", Severity = "major", Description = "Hands clap behind Carolyn." },
                        new() { Time = "00:42:40", Severity = "major", Description = "Figure on top of wardrobe." }
                    ]
                }
            };

            string json = JsonSerializer.Serialize(example, JsonOptions);
            await File.WriteAllTextAsync(examplePath, json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write custom-jumpscares.example.json");
        }
    }

    public sealed class CustomMovieEntry
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("year")]
        public int? Year { get; set; }

        [JsonPropertyName("tmdbId")]
        public string? TmdbId { get; set; }

        [JsonPropertyName("imdbId")]
        public string? ImdbId { get; set; }

        [JsonPropertyName("season")]
        public int? Season { get; set; }

        [JsonPropertyName("episode")]
        public int? Episode { get; set; }

        [JsonPropertyName("runtimeMinutes")]
        public int? RuntimeMinutes { get; set; }

        [JsonPropertyName("scares")]
        public List<CustomScareEntry> Scares { get; set; } = [];
    }

    public sealed class CustomScareEntry
    {
        [JsonPropertyName("time")]
        public string Time { get; set; } = string.Empty;

        [JsonPropertyName("severity")]
        public string Severity { get; set; } = "minor";

        [JsonPropertyName("description")]
        public string? Description { get; set; }
    }
}
