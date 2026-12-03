using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Jellyfin.Plugin.JumpscareWarnings.Providers;
using Jellyfin.Plugin.JumpscareWarnings.Subtitles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Services;

public sealed class JumpscareScannerService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly JumpscareCacheService _cache;
    private readonly CustomJsonProvider _customJsonProvider;
    private readonly WhenJumpScareProvider _whenJumpScareProvider;
    private readonly WheresTheJumpProvider _wheresTheJumpProvider;
    private readonly FfmpegAudioDetector _audioDetector;
    private readonly SrtSubtitleService _subtitleService;
    private readonly ILogger<JumpscareScannerService> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _inFlightItems = new();

    public JumpscareScannerService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        JumpscareCacheService cache,
        CustomJsonProvider customJsonProvider,
        WhenJumpScareProvider whenJumpScareProvider,
        WheresTheJumpProvider wheresTheJumpProvider,
        FfmpegAudioDetector audioDetector,
        SrtSubtitleService subtitleService,
        ILogger<JumpscareScannerService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _cache = cache;
        _customJsonProvider = customJsonProvider;
        _whenJumpScareProvider = whenJumpScareProvider;
        _wheresTheJumpProvider = wheresTheJumpProvider;
        _audioDetector = audioDetector;
        _subtitleService = subtitleService;
        _logger = logger;
    }

    public async Task ScanLibraryAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        bool force = config.ForceRescan;
        List<BaseItem> items = GetEligibleItems(config);
        _logger.LogInformation("Jumpscare Warnings scan starting across {Count} eligible items (ForceRescan={Force}).", items.Count, force);

        if (items.Count == 0)
        {
            progress?.Report(100);
            return;
        }

        int processed = 0;
        foreach (BaseItem item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await ScanSingleItemAsync(item, config, force, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error scanning item '{Name}' ({Id}) for jumpscares.", item.Name, item.Id);
            }

            processed++;
            progress?.Report((double)processed / items.Count * 100.0);
        }

        if (force && Plugin.Instance is not null)
        {
            Plugin.Instance.Configuration.ForceRescan = false;
            Plugin.Instance.SaveConfiguration();
        }

        _logger.LogInformation("Jumpscare Warnings scan finished ({Processed} items evaluated).", processed);
    }

    public async Task<ScanCacheEntry?> ScanItemByIdAsync(Guid itemId, bool force, CancellationToken cancellationToken)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!IsItemEligible(item, config))
        {
            return null;
        }

        return await ScanSingleItemAsync(item, config, force, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanCacheEntry?> ScanSingleItemAsync(
        BaseItem item,
        PluginConfiguration config,
        bool force,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return null;
        }

        if (!_inFlightItems.TryAdd(item.Id, 0))
        {
            return null;
        }

        try
        {
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(item.Path);
            if (!force && _cache.TryGetFreshEntry(item.Id, item.Path, lastWriteUtc, out ScanCacheEntry? cached))
            {
                return cached;
            }

            MediaLookupQuery query = BuildLookupQuery(item);
            JumpscareLookupResult? lookup = null;

            // Waterfall: Custom JSON -> WhenJumpScare (TMDB) -> WheresTheJump -> Local FFmpeg Audio Fallback
            if (config.EnableCustomJson)
            {
                lookup = await _customJsonProvider.LookupAsync(query, cancellationToken).ConfigureAwait(false);
            }

            if (lookup is null && config.EnableWhenJumpScare)
            {
                lookup = await _whenJumpScareProvider.LookupAsync(query, cancellationToken).ConfigureAwait(false);
            }

            if (lookup is null && config.EnableWheresTheJump)
            {
                lookup = await _wheresTheJumpProvider.LookupAsync(query, cancellationToken).ConfigureAwait(false);
            }

            if (lookup is null && config.EnableFfmpegFallback)
            {
                lookup = await _audioDetector.DetectAsync(item.Path, config, cancellationToken).ConfigureAwait(false);
            }

            SubtitleGenerationOutcome? outcome = null;
            if (lookup is not null && lookup.Events.Count > 0)
            {
                outcome = await _subtitleService.GenerateSubtitlesAsync(item, lookup, config, cancellationToken).ConfigureAwait(false);

                // Tell Jellyfin to re-index external subtitle streams so Moonfin sees the new tracks immediately
                if (!string.IsNullOrWhiteSpace(outcome.StandalonePath) || !string.IsNullOrWhiteSpace(outcome.MergedPath))
                {
                    QueueSubtitleRefresh(item);
                }
            }

            var entry = new ScanCacheEntry
            {
                ItemId = item.Id,
                ItemName = FormatDisplayName(item),
                MediaPath = item.Path,
                MediaLastWriteUtc = lastWriteUtc,
                ScannedUtc = DateTime.UtcNow,
                Source = lookup?.Source ?? JumpscareSource.None,
                ScareCount = lookup?.Events.Count ?? 0,
                StandaloneSubtitlePath = outcome?.StandalonePath,
                MergedSubtitlePath = outcome?.MergedPath,
                StatusMessage = outcome?.Note ?? (lookup is null || lookup.Events.Count == 0 ? "No jumpscares detected." : "OK")
            };

            await _cache.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);
            return entry;
        }
        finally
        {
            _inFlightItems.TryRemove(item.Id, out _);
        }
    }

    public List<BaseItem> GetEligibleItems(PluginConfiguration config)
    {
        var kinds = new List<BaseItemKind>(2);
        if (config.IncludeMovies)
        {
            kinds.Add(BaseItemKind.Movie);
        }

        if (config.IncludeEpisodes)
        {
            kinds.Add(BaseItemKind.Episode);
        }

        if (kinds.Count == 0)
        {
            return [];
        }

        var results = new List<BaseItem>();
        var selectedLibGuids = (config.SelectedLibraryIds ?? [])
            .Select(s => Guid.TryParse(s, out Guid g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .Distinct()
            .ToList();

        if (selectedLibGuids.Count > 0)
        {
            foreach (Guid libId in selectedLibGuids)
            {
                var query = new InternalItemsQuery
                {
                    IncludeItemTypes = [.. kinds],
                    Recursive = true,
                    IsVirtualItem = false,
                    AncestorIds = [libId]
                };
                results.AddRange(_libraryManager.GetItemList(query));
            }
        }
        else
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = [.. kinds],
                Recursive = true,
                IsVirtualItem = false
            };
            results.AddRange(_libraryManager.GetItemList(query));
        }

        HashSet<string> genreFilter = ParseGenreFilter(config.GenreFilterCsv);

        return results
            .DistinctBy(i => i.Id)
            .Where(i => !string.IsNullOrWhiteSpace(i.Path))
            .Where(i => MatchesGenreFilter(i, genreFilter))
            .OrderBy(i => i.Name)
            .ToList();
    }

    public bool IsItemEligible(BaseItem item, PluginConfiguration config)
    {
        if (item.IsVirtualItem || string.IsNullOrWhiteSpace(item.Path))
        {
            return false;
        }

        bool typeOk = (item is Movie && config.IncludeMovies) || (item is Episode && config.IncludeEpisodes);
        if (!typeOk)
        {
            return false;
        }

        var selectedLibGuids = (config.SelectedLibraryIds ?? [])
            .Select(s => Guid.TryParse(s, out Guid g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToHashSet();

        if (selectedLibGuids.Count > 0)
        {
            BaseItem? topParent = item.GetTopParent();
            if (topParent is null || !selectedLibGuids.Contains(topParent.Id))
            {
                return false;
            }
        }

        HashSet<string> genreFilter = ParseGenreFilter(config.GenreFilterCsv);
        return MatchesGenreFilter(item, genreFilter);
    }

    private static MediaLookupQuery BuildLookupQuery(BaseItem item)
    {
        item.ProviderIds.TryGetValue(MetadataProvider.Tmdb.ToString(), out string? tmdbId);
        item.ProviderIds.TryGetValue(MetadataProvider.Imdb.ToString(), out string? imdbId);

        if (item is Episode ep)
        {
            string? seriesTmdb = null;
            string? seriesImdb = null;
            ep.Series?.ProviderIds.TryGetValue(MetadataProvider.Tmdb.ToString(), out seriesTmdb);
            ep.Series?.ProviderIds.TryGetValue(MetadataProvider.Imdb.ToString(), out seriesImdb);

            return new MediaLookupQuery(
                Title: ep.Name,
                Year: ep.ProductionYear ?? ep.Series?.ProductionYear,
                TmdbId: tmdbId ?? seriesTmdb,
                ImdbId: imdbId ?? seriesImdb,
                IsEpisode: true,
                SeriesName: ep.SeriesName,
                SeasonNumber: ep.ParentIndexNumber,
                EpisodeNumber: ep.IndexNumber);
        }

        return new MediaLookupQuery(
            Title: item.Name,
            Year: item.ProductionYear,
            TmdbId: tmdbId,
            ImdbId: imdbId,
            IsEpisode: false);
    }

    private void QueueSubtitleRefresh(BaseItem item)
    {
        try
        {
            var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.Default,
                ImageRefreshMode = MetadataRefreshMode.None,
                ReplaceAllMetadata = false,
                ReplaceAllImages = false,
                EnableRemoteContentProbe = false
            };

            _providerManager.QueueRefresh(item.Id, options, RefreshPriority.Low);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not queue metadata refresh for '{Name}'.", item.Name);
        }
    }

    private static HashSet<string> ParseGenreFilter(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return csv
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool MatchesGenreFilter(BaseItem item, HashSet<string> genreFilter)
    {
        if (genreFilter.Count == 0)
        {
            return true;
        }

        if (item.Genres is { Length: > 0 } && item.Genres.Any(g => genreFilter.Contains(g)))
        {
            return true;
        }

        if (item is Episode ep && ep.Series?.Genres is { Length: > 0 } && ep.Series.Genres.Any(g => genreFilter.Contains(g)))
        {
            return true;
        }

        return false;
    }

    private static string FormatDisplayName(BaseItem item)
    {
        if (item is Episode ep)
        {
            return $"{ep.SeriesName} S{ep.ParentIndexNumber:00}E{ep.IndexNumber:00} - {ep.Name}";
        }

        return item.ProductionYear.HasValue ? $"{item.Name} ({item.ProductionYear})" : item.Name;
    }
}
