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
    private readonly JumpscareOverrideService _overrides;
    private readonly CustomJsonProvider _customJsonProvider;
    private readonly WhenJumpScareProvider _whenJumpScareProvider;
    private readonly WheresTheJumpProvider _wheresTheJumpProvider;
    private readonly FfmpegAudioDetector _audioDetector;
    private readonly SrtSubtitleService _subtitleService;
    private readonly ILogger<JumpscareScannerService> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _inFlightItems = new();
    private readonly object _batchLock = new();
    private CancellationTokenSource? _batchCts;
    private BatchScanStatusDto _batchStatus = new();

    public JumpscareScannerService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        JumpscareCacheService cache,
        JumpscareOverrideService overrides,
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
        _overrides = overrides;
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
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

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

    public BatchScanStatusDto GetBatchScanStatus()
    {
        lock (_batchLock)
        {
            return new BatchScanStatusDto
            {
                IsRunning = _batchStatus.IsRunning,
                TotalItems = _batchStatus.TotalItems,
                CompletedItems = _batchStatus.CompletedItems,
                CurrentItemName = _batchStatus.CurrentItemName,
                StartedUtc = _batchStatus.StartedUtc,
                FinishedUtc = _batchStatus.FinishedUtc
            };
        }
    }

    public BatchScanStatusDto StartBatchScan(IReadOnlyCollection<Guid> itemIds)
    {
        List<Guid> distinctIds = itemIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (distinctIds.Count == 0)
        {
            return GetBatchScanStatus();
        }

        CancellationTokenSource cts;
        BatchScanStatusDto snapshot;
        lock (_batchLock)
        {
            try
            {
                _batchCts?.Cancel();
            }
            catch
            {
                // Ignore if already disposed
            }

            cts = new CancellationTokenSource();
            _batchCts = cts;
            _batchStatus = new BatchScanStatusDto
            {
                IsRunning = true,
                TotalItems = distinctIds.Count,
                CompletedItems = 0,
                CurrentItemName = "Starting...",
                StartedUtc = DateTime.UtcNow,
                FinishedUtc = null
            };

            snapshot = new BatchScanStatusDto
            {
                IsRunning = _batchStatus.IsRunning,
                TotalItems = _batchStatus.TotalItems,
                CompletedItems = _batchStatus.CompletedItems,
                CurrentItemName = _batchStatus.CurrentItemName,
                StartedUtc = _batchStatus.StartedUtc,
                FinishedUtc = _batchStatus.FinishedUtc
            };
        }

        _ = Task.Run(() => RunBatchScanAsync(distinctIds, cts), CancellationToken.None);
        return snapshot;
    }

    public BatchScanStatusDto CancelBatchScan()
    {
        lock (_batchLock)
        {
            try
            {
                _batchCts?.Cancel();
            }
            catch
            {
                // Ignore if already disposed
            }

            return new BatchScanStatusDto
            {
                IsRunning = _batchStatus.IsRunning,
                TotalItems = _batchStatus.TotalItems,
                CompletedItems = _batchStatus.CompletedItems,
                CurrentItemName = _batchStatus.CurrentItemName,
                StartedUtc = _batchStatus.StartedUtc,
                FinishedUtc = _batchStatus.FinishedUtc
            };
        }
    }

    private async Task RunBatchScanAsync(List<Guid> itemIds, CancellationTokenSource cts)
    {
        try
        {
            foreach (Guid id in itemIds)
            {
                if (cts.Token.IsCancellationRequested)
                {
                    break;
                }

                BaseItem? item = _libraryManager.GetItemById(id);
                string displayName = item is not null ? FormatDisplayName(item) : id.ToString();

                lock (_batchLock)
                {
                    if (ReferenceEquals(_batchCts, cts))
                    {
                        _batchStatus.CurrentItemName = displayName;
                    }
                }

                try
                {
                    await ScanItemByIdAsync(id, force: true, cts.Token, bypassEligibility: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Batch rescan failed for item '{Name}' ({Id}).", displayName, id);
                }

                lock (_batchLock)
                {
                    if (ReferenceEquals(_batchCts, cts))
                    {
                        _batchStatus.CompletedItems++;
                    }
                }
            }
        }
        finally
        {
            lock (_batchLock)
            {
                if (ReferenceEquals(_batchCts, cts))
                {
                    _batchStatus.IsRunning = false;
                    _batchStatus.CurrentItemName = null;
                    _batchStatus.FinishedUtc = DateTime.UtcNow;
                    _batchCts = null;
                }
            }

            cts.Dispose();
        }
    }

    public async Task<ScanCacheEntry?> ScanItemByIdAsync(
        Guid itemId,
        bool force,
        CancellationToken cancellationToken,
        bool bypassEligibility = false)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!bypassEligibility && !IsItemEligible(item, config))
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
            await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(item.Path);
            if (!force && _cache.TryGetFreshEntry(item.Id, item.Path, lastWriteUtc, out ScanCacheEntry? cached))
            {
                return cached;
            }

            _cache.TryGetCachedEntry(item.Id, out ScanCacheEntry? previousEntry);

            // Fast path: if this is a v1.0.0.0 entry with unchanged media file, import timestamps directly from its existing .srt
            if (!force &&
                previousEntry is not null &&
                previousEntry.ScareCount > 0 &&
                !previousEntry.HasStoredEvents &&
                string.Equals(previousEntry.MediaPath, item.Path, StringComparison.Ordinal) &&
                previousEntry.MediaLastWriteUtc == lastWriteUtc &&
                await TryBackfillEntryFromSrtAsync(previousEntry, config, cancellationToken).ConfigureAwait(false))
            {
                await _cache.UpsertAsync(previousEntry, cancellationToken).ConfigureAwait(false);
                return previousEntry;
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
                lookup = await _audioDetector.DetectAsync(item.Path, config, cancellationToken, item.Id).ConfigureAwait(false);
            }

            List<JumpscareEvent> rawScannedEvents = [];
            bool deleteMinors = config.MajorScaresOnly && config.DeleteMinorScares;
            if (lookup is not null)
            {
                foreach (JumpscareEvent ev in lookup.Events)
                {
                    if (deleteMinors && ev.Severity == JumpscareSeverity.Minor)
                    {
                        continue;
                    }

                    JumpscareEvent stamped = ev.Clone();
                    stamped.Source = stamped.Source != JumpscareSource.None ? stamped.Source : lookup.Source;
                    stamped.Id = string.IsNullOrWhiteSpace(stamped.Id)
                        ? JumpscareEvent.CreateScannedId(stamped.Source, stamped.Timestamp)
                        : stamped.Id;
                    stamped.Enabled = true;
                    rawScannedEvents.Add(stamped);
                }
            }

            // If an API/JSON provider matched and AlwaysRunFfmpegWithApi or VerifyApiTimestampsWithAudio is enabled,
            // run a single 16 kHz FFmpeg audio pass to verify API timestamps and/or add distinct audio spikes.
            if (lookup is not null &&
                lookup.Source != JumpscareSource.AudioAnalysis &&
                (config.AlwaysRunFfmpegWithApi || config.VerifyApiTimestampsWithAudio))
            {
                List<AudioWindowStats>? audioWindows = await _audioDetector
                    .GetOrExtractAudioWindowsAsync(item.Path, cancellationToken, item.Id)
                    .ConfigureAwait(false);

                if (audioWindows is { Count: >= 40 })
                {
                    if (config.VerifyApiTimestampsWithAudio && rawScannedEvents.Count > 0)
                    {
                        FfmpegAudioDetector.VerifyApiEventsAgainstAudio(rawScannedEvents, audioWindows);
                    }

                    if (config.AlwaysRunFfmpegWithApi)
                    {
                        List<JumpscareEvent> audioSpikes = FfmpegAudioDetector.AnalyzeWindows(
                            audioWindows,
                            config.AudioSensitivity,
                            config.AudioCooldownSeconds,
                            config.AudioIgnoreEdgeSeconds,
                            config.MaxAudioDetectionsPerHour);

                        if (deleteMinors)
                        {
                            audioSpikes.RemoveAll(e => e.Severity == JumpscareSeverity.Minor);
                        }

                        FfmpegAudioDetector.MergeSupplementalAudioEvents(
                            rawScannedEvents,
                            audioSpikes,
                            Math.Max(15.0, config.AudioCooldownSeconds * 0.6));
                    }
                }
            }

            JumpscareSource primarySource = rawScannedEvents.Count > 0
                ? (lookup?.Source ?? JumpscareSource.None)
                : JumpscareSource.None;
            ItemOverrideEntry? overrideEntry = _overrides.GetOverride(item.Id);

            var tempCache = new ScanCacheEntry
            {
                Source = primarySource,
                ScannedEvents = rawScannedEvents,
                HasStoredEvents = true
            };

            List<JumpscareEvent> effectiveEvents = JumpscareOverrideService.MergeEffectiveEvents(
                tempCache,
                overrideEntry,
                config.MajorScaresOnly,
                config.DeleteMinorScares,
                config.TrustFfmpegOverApi);
            if (primarySource == JumpscareSource.None && effectiveEvents.Any(e => e.Source == JumpscareSource.ManualCustom))
            {
                primarySource = JumpscareSource.ManualCustom;
            }

            bool hadPreviousSubtitles = previousEntry is not null &&
                (!string.IsNullOrWhiteSpace(previousEntry.StandaloneSubtitlePath) ||
                 !string.IsNullOrWhiteSpace(previousEntry.MergedSubtitlePath));

            SubtitleGenerationOutcome? outcome = null;
            if (effectiveEvents.Count > 0 || hadPreviousSubtitles)
            {
                var effectiveLookup = new JumpscareLookupResult
                {
                    Source = primarySource,
                    Events = effectiveEvents,
                    ExpectedRuntimeMinutes = lookup?.ExpectedRuntimeMinutes,
                    SourceUrl = lookup?.SourceUrl
                };

                outcome = await _subtitleService.GenerateSubtitlesAsync(item, effectiveLookup, config, cancellationToken).ConfigureAwait(false);

                // Tell Jellyfin to re-index external subtitle streams so Moonfin sees additions or removals immediately
                if (!string.IsNullOrWhiteSpace(outcome.StandalonePath) ||
                    !string.IsNullOrWhiteSpace(outcome.MergedPath) ||
                    outcome.DeletedExistingFiles)
                {
                    QueueSubtitleRefresh(item);
                }
            }

            int enabledCount = effectiveEvents.Count(e => e.Enabled);
            var entry = new ScanCacheEntry
            {
                ItemId = item.Id,
                ItemName = FormatDisplayName(item),
                MediaPath = item.Path,
                MediaLastWriteUtc = lastWriteUtc,
                ScannedUtc = DateTime.UtcNow,
                Source = primarySource,
                ScareCount = effectiveEvents.Count,
                EnabledScareCount = enabledCount,
                HasStoredEvents = true,
                ScannedEvents = rawScannedEvents,
                ExpectedRuntimeMinutes = lookup?.ExpectedRuntimeMinutes,
                SourceUrl = lookup?.SourceUrl,
                StandaloneSubtitlePath = outcome?.StandalonePath,
                MergedSubtitlePath = outcome?.MergedPath,
                StatusMessage = outcome?.Note ?? (effectiveEvents.Count == 0 ? "No jumpscares detected." : "OK")
            };

            await _cache.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);
            return entry;
        }
        finally
        {
            _inFlightItems.TryRemove(item.Id, out _);
        }
    }

    /// <summary>
    /// Returns all non-virtual Movies and TV Shows (grouped into Seasons -> Episodes) with
    /// in-memory scan/override summaries for the Dashboard GUI. Never performs disk I/O per item.
    /// </summary>
    public async Task<CatalogResponseDto> GetCatalogAsync(CancellationToken cancellationToken)
    {
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false
        };

        IReadOnlyList<BaseItem> allItems = _libraryManager.GetItemList(query);

        var movies = new List<CatalogMovieDto>();
        var episodesBySeries = new Dictionary<string, (string Name, int? Year, List<Episode> Episodes)>(StringComparer.OrdinalIgnoreCase);

        foreach (BaseItem item in allItems)
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            if (item is Movie movie)
            {
                (bool isScanned, bool needsBackfill, JumpscareSource primarySource, int totalScares, int enabledScares, int discrepancyCount, bool hasCustom) =
                    SummarizeItemState(movie.Id);

                movies.Add(new CatalogMovieDto
                {
                    ItemId = movie.Id,
                    Name = movie.Name,
                    Year = movie.ProductionYear,
                    IsScanned = isScanned,
                    NeedsEventBackfill = needsBackfill,
                    PrimarySource = primarySource.ToString(),
                    PrimarySourceDisplay = primarySource.ToDisplayName(),
                    TotalScares = totalScares,
                    EnabledScares = enabledScares,
                    DiscrepancyCount = discrepancyCount,
                    HasCustomizations = hasCustom
                });
            }
            else if (item is Episode ep)
            {
                string seriesName = !string.IsNullOrWhiteSpace(ep.Series?.Name)
                    ? ep.Series!.Name
                    : (!string.IsNullOrWhiteSpace(ep.SeriesName) ? ep.SeriesName : "Unknown Series");

                string seriesKey = ep.Series is not null && ep.Series.Id != Guid.Empty
                    ? ep.Series.Id.ToString("N")
                    : $"name:{TitleNormalizer.Normalize(seriesName)}";

                if (!episodesBySeries.TryGetValue(seriesKey, out var bucket))
                {
                    bucket = (seriesName, ep.Series?.ProductionYear ?? ep.ProductionYear, []);
                    episodesBySeries[seriesKey] = bucket;
                }

                bucket.Episodes.Add(ep);
            }
        }

        movies.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var seriesList = new List<CatalogSeriesDto>(episodesBySeries.Count);
        foreach (KeyValuePair<string, (string Name, int? Year, List<Episode> Episodes)> kvp in episodesBySeries)
        {
            var seasonGroups = kvp.Value.Episodes
                .GroupBy(e => e.ParentIndexNumber ?? 1)
                .OrderBy(g => g.Key == 0 ? int.MaxValue : g.Key);

            var seasons = new List<CatalogSeasonDto>();
            int seriesScanned = 0;
            int seriesTotalScares = 0;
            int seriesEnabledScares = 0;
            int seriesDiscrepancies = 0;
            bool seriesHasCustom = false;

            foreach (IGrouping<int, Episode> seasonGroup in seasonGroups)
            {
                int seasonNum = seasonGroup.Key;
                var episodeDtos = new List<CatalogEpisodeDto>();

                foreach (Episode ep in seasonGroup
                    .OrderBy(e => e.IndexNumber ?? int.MaxValue)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                {
                    (bool isScanned, bool needsBackfill, JumpscareSource primarySource, int totalScares, int enabledScares, int discrepancyCount, bool hasCustom) =
                        SummarizeItemState(ep.Id);

                    if (isScanned) seriesScanned++;
                    seriesTotalScares += totalScares;
                    seriesEnabledScares += enabledScares;
                    seriesDiscrepancies += discrepancyCount;
                    seriesHasCustom |= hasCustom;

                    episodeDtos.Add(new CatalogEpisodeDto
                    {
                        ItemId = ep.Id,
                        Name = ep.Name,
                        SeasonNumber = ep.ParentIndexNumber,
                        EpisodeNumber = ep.IndexNumber,
                        IsScanned = isScanned,
                        NeedsEventBackfill = needsBackfill,
                        PrimarySource = primarySource.ToString(),
                        PrimarySourceDisplay = primarySource.ToDisplayName(),
                        TotalScares = totalScares,
                        EnabledScares = enabledScares,
                        DiscrepancyCount = discrepancyCount,
                        HasCustomizations = hasCustom
                    });
                }

                seasons.Add(new CatalogSeasonDto
                {
                    SeasonNumber = seasonNum,
                    Name = seasonNum == 0 ? "Specials" : $"Season {seasonNum}",
                    EpisodeCount = episodeDtos.Count,
                    TotalScares = episodeDtos.Sum(e => e.TotalScares),
                    EnabledScares = episodeDtos.Sum(e => e.EnabledScares),
                    DiscrepancyCount = episodeDtos.Sum(e => e.DiscrepancyCount),
                    Episodes = episodeDtos
                });
            }

            seriesList.Add(new CatalogSeriesDto
            {
                SeriesKey = kvp.Key,
                Name = kvp.Value.Name,
                Year = kvp.Value.Year,
                EpisodeCount = kvp.Value.Episodes.Count,
                ScannedEpisodeCount = seriesScanned,
                TotalScares = seriesTotalScares,
                EnabledScares = seriesEnabledScares,
                DiscrepancyCount = seriesDiscrepancies,
                HasCustomizations = seriesHasCustom,
                Seasons = seasons
            });
        }

        seriesList.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        return new CatalogResponseDto
        {
            Movies = movies,
            Series = seriesList
        };
    }

    public async Task<int> ReapplyAudioTuningAsync(CancellationToken cancellationToken)
    {
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        List<ScanCacheEntry> allEntries = _cache.GetAllEntries();
        int updatedCount = 0;

        foreach (ScanCacheEntry entry in allEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only re-evaluate items whose source is AudioAnalysis or None (don't overwrite human database matches)
            if (entry.Source != JumpscareSource.AudioAnalysis && entry.Source != JumpscareSource.None)
            {
                continue;
            }

            List<AudioWindowStats>? profile = await _audioDetector
                .TryLoadCachedProfileAsync(entry.ItemId, DateTime.MinValue, cancellationToken)
                .ConfigureAwait(false);

            if (profile is null || profile.Count < 40)
            {
                continue;
            }

            BaseItem? item = _libraryManager.GetItemById(entry.ItemId);
            if (item is null || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
            {
                continue;
            }

            List<JumpscareEvent> detected = FfmpegAudioDetector.AnalyzeWindows(
                profile,
                config.AudioSensitivity,
                config.AudioCooldownSeconds,
                config.AudioIgnoreEdgeSeconds,
                config.MaxAudioDetectionsPerHour);

            bool deleteMinors = config.MajorScaresOnly && config.DeleteMinorScares;
            List<JumpscareEvent> stamped = detected
                .Where(ev => !deleteMinors || ev.Severity == JumpscareSeverity.Major)
                .Select(ev =>
                {
                    JumpscareEvent copy = ev.Clone();
                    copy.Source = JumpscareSource.AudioAnalysis;
                    copy.Id = JumpscareEvent.CreateScannedId(JumpscareSource.AudioAnalysis, copy.Timestamp);
                    copy.Enabled = true;
                    return copy;
                })
                .ToList();

            entry.ScannedEvents = stamped;
            entry.HasStoredEvents = true;
            entry.Source = stamped.Count > 0 ? JumpscareSource.AudioAnalysis : JumpscareSource.None;
            await _cache.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);

            await RegenerateItemSubtitlesAsync(item, cancellationToken).ConfigureAwait(false);
            updatedCount++;
        }

        _logger.LogInformation("Re-applied FFmpeg audio tuning to {Count} cached audio profiles.", updatedCount);
        return updatedCount;
    }

    public async Task<int> SyncMajorMinorSettingsAsync(CancellationToken cancellationToken)
    {
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        bool deleteMinors = config.MajorScaresOnly && config.DeleteMinorScares;
        List<ScanCacheEntry> allEntries = _cache.GetAllEntries();
        int updatedCount = 0;

        foreach (ScanCacheEntry entry in allEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!entry.HasStoredEvents)
            {
                continue;
            }

            bool entryChanged = false;
            if (deleteMinors)
            {
                List<string> minorIds = entry.ScannedEvents
                    .Where(e => e.Severity == JumpscareSeverity.Minor)
                    .Select(e => string.IsNullOrWhiteSpace(e.Id)
                        ? JumpscareEvent.CreateScannedId(e.Source != JumpscareSource.None ? e.Source : entry.Source, e.Timestamp)
                        : e.Id)
                    .ToList();

                if (minorIds.Count > 0)
                {
                    entry.ScannedEvents.RemoveAll(e => e.Severity == JumpscareSeverity.Minor);
                    if (entry.ScannedEvents.Count == 0)
                    {
                        entry.Source = JumpscareSource.None;
                    }

                    await _overrides.RemoveDeletedScannedIdsAsync(entry.ItemId, minorIds, cancellationToken).ConfigureAwait(false);
                    entryChanged = true;
                }
            }

            // If API timestamp verification is enabled and a cached audio profile exists, verify unchecked API events immediately
            if (config.VerifyApiTimestampsWithAudio &&
                entry.ScannedEvents.Any(e =>
                    e.Source != JumpscareSource.AudioAnalysis &&
                    e.Source != JumpscareSource.ManualCustom &&
                    e.AudioVerification == AudioVerificationStatus.NotChecked))
            {
                List<AudioWindowStats>? cachedProfile = await _audioDetector
                    .TryLoadCachedProfileAsync(entry.ItemId, DateTime.MinValue, cancellationToken)
                    .ConfigureAwait(false);

                if (cachedProfile is { Count: >= 40 })
                {
                    FfmpegAudioDetector.VerifyApiEventsAgainstAudio(entry.ScannedEvents, cachedProfile);
                    entryChanged = true;
                }
            }

            bool hasDiscrepancy = entry.ScannedEvents.Any(e => e.AudioVerification == AudioVerificationStatus.Discrepancy);

            ItemOverrideEntry? ov = _overrides.GetOverride(entry.ItemId);
            List<JumpscareEvent> effective = JumpscareOverrideService.MergeEffectiveEvents(
                entry,
                ov,
                config.MajorScaresOnly,
                config.DeleteMinorScares,
                config.TrustFfmpegOverApi);

            int newEnabled = effective.Count(e => e.Enabled);
            if (!entryChanged && !hasDiscrepancy && effective.Count == entry.ScareCount && newEnabled == entry.EnabledScareCount)
            {
                continue;
            }

            entry.ScareCount = effective.Count;
            entry.EnabledScareCount = newEnabled;
            await _cache.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);

            BaseItem? item = _libraryManager.GetItemById(entry.ItemId);
            if (item is not null && !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
            {
                await RegenerateItemSubtitlesAsync(item, cancellationToken).ConfigureAwait(false);
            }

            updatedCount++;
        }

        _logger.LogInformation(
            "Synced Major/Minor settings (MajorOnly={MajorOnly}, DeleteMinors={DeleteMinors}) across {Count} items.",
            config.MajorScaresOnly,
            deleteMinors,
            updatedCount);

        return updatedCount;
    }

    public async Task<int> BackfillLegacySrtEntriesAsync(CancellationToken cancellationToken)
    {
        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        List<ScanCacheEntry> pending = _cache.GetEntriesNeedingBackfill();
        if (pending.Count == 0)
        {
            return 0;
        }

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var updated = new List<ScanCacheEntry>(pending.Count);

        foreach (ScanCacheEntry entry in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryBackfillEntryFromSrtAsync(entry, config, cancellationToken).ConfigureAwait(false))
            {
                updated.Add(entry);
            }
        }

        if (updated.Count > 0)
        {
            await _cache.UpsertBatchAsync(updated, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Backfilled timestamps from existing .srt files for {Count} legacy cache entries.",
                updated.Count);
        }

        return updated.Count;
    }

    private async Task<bool> TryBackfillEntryFromSrtAsync(
        ScanCacheEntry entry,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.MediaPath))
        {
            return false;
        }

        List<string> candidatePaths = SrtSubtitleService.ResolveCandidateGeneratedSrtPaths(entry.MediaPath, config, entry);
        foreach (string srtPath in candidatePaths)
        {
            if (!File.Exists(srtPath))
            {
                continue;
            }

            try
            {
                string content = await File.ReadAllTextAsync(srtPath, cancellationToken).ConfigureAwait(false);
                List<JumpscareEvent> extracted = SrtSubtitleService.ExtractEventsFromGeneratedSrt(
                    content,
                    entry.Source,
                    config.LeadTimeSeconds);

                if (config.MajorScaresOnly && config.DeleteMinorScares)
                {
                    extracted.RemoveAll(e => e.Severity == JumpscareSeverity.Minor);
                }

                if (extracted.Count == 0)
                {
                    continue;
                }

                entry.ScannedEvents = extracted;
                entry.HasStoredEvents = true;
                if (entry.Source == JumpscareSource.None)
                {
                    entry.Source = extracted[0].Source;
                }

                List<JumpscareEvent> effective = JumpscareOverrideService.MergeEffectiveEvents(
                    entry,
                    _overrides.GetOverride(entry.ItemId),
                    config.MajorScaresOnly,
                    config.DeleteMinorScares,
                    config.TrustFfmpegOverApi);
                entry.ScareCount = effective.Count;
                entry.EnabledScareCount = effective.Count(e => e.Enabled);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not backfill timestamps from '{Path}'.", srtPath);
            }
        }

        return false;
    }

    public async Task<ItemJumpscareDetailDto?> GetItemDetailAsync(Guid itemId, CancellationToken cancellationToken)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null || (item is not Movie && item is not Episode))
        {
            return null;
        }

        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (_cache.TryGetCachedEntry(item.Id, out ScanCacheEntry? cached) &&
            cached is not null &&
            cached.ScareCount > 0 &&
            !cached.HasStoredEvents)
        {
            if (await TryBackfillEntryFromSrtAsync(cached, config, cancellationToken).ConfigureAwait(false))
            {
                await _cache.UpsertAsync(cached, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (cached is null && !string.IsNullOrWhiteSpace(item.Path))
        {
            // Even if cache was cleared or never existed, check if a generated warning .srt is already on disk
            var probeEntry = new ScanCacheEntry
            {
                ItemId = item.Id,
                ItemName = FormatDisplayName(item),
                MediaPath = item.Path,
                MediaLastWriteUtc = File.Exists(item.Path) ? File.GetLastWriteTimeUtc(item.Path) : DateTime.UtcNow,
                ScannedUtc = DateTime.UtcNow,
                Source = JumpscareSource.None
            };

            if (await TryBackfillEntryFromSrtAsync(probeEntry, config, cancellationToken).ConfigureAwait(false))
            {
                await _cache.UpsertAsync(probeEntry, cancellationToken).ConfigureAwait(false);
            }
        }

        return BuildItemDetailDto(item);
    }

    public async Task<ItemJumpscareDetailDto?> SaveItemEditsAsync(
        Guid itemId,
        SaveItemEditsRequest request,
        CancellationToken cancellationToken)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null || (item is not Movie && item is not Episode))
        {
            return null;
        }

        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        _cache.TryGetCachedEntry(itemId, out ScanCacheEntry? cached);
        List<JumpscareEvent> scannedEvents = cached?.ScannedEvents ?? [];
        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        await _overrides.ApplyEditsAsync(itemId, request.Events ?? [], scannedEvents, config.MajorScaresOnly, cancellationToken).ConfigureAwait(false);
        await RegenerateItemSubtitlesAsync(item, cancellationToken).ConfigureAwait(false);

        return BuildItemDetailDto(item);
    }

    public async Task<ItemJumpscareDetailDto?> AddCustomJumpscareAsync(
        Guid itemId,
        AddCustomJumpscareRequest request,
        CancellationToken cancellationToken)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null || (item is not Movie && item is not Episode))
        {
            return null;
        }

        if (!TitleNormalizer.TryParseTimestamp(request.Timestamp, out TimeSpan ts))
        {
            throw new ArgumentException("Invalid timestamp format. Use HH:MM:SS, MM:SS, or seconds (e.g. 00:42:15 or 14:30).");
        }

        if (ts < TimeSpan.FromSeconds(1))
        {
            throw new ArgumentException("Timestamp must be at least 00:00:01.");
        }

        if (item.RunTimeTicks.HasValue && ts > TimeSpan.FromTicks(item.RunTimeTicks.Value) + TimeSpan.FromSeconds(5))
        {
            throw new ArgumentException("Timestamp exceeds the media item's runtime.");
        }

        JumpscareSeverity severity = string.Equals(request.Severity, "Minor", StringComparison.OrdinalIgnoreCase)
            ? JumpscareSeverity.Minor
            : JumpscareSeverity.Major;

        string? prompt = string.IsNullOrWhiteSpace(request.CustomPrompt) ? null : request.CustomPrompt.Trim();

        var customEvent = new JumpscareEvent
        {
            Id = $"custom:{Guid.NewGuid():N}",
            Timestamp = ts,
            Source = JumpscareSource.ManualCustom,
            Severity = severity,
            CustomPrompt = prompt,
            Enabled = true
        };

        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _overrides.AddCustomEventAsync(itemId, customEvent, cancellationToken).ConfigureAwait(false);
        await RegenerateItemSubtitlesAsync(item, cancellationToken).ConfigureAwait(false);

        return BuildItemDetailDto(item);
    }

    public async Task<ItemJumpscareDetailDto?> DeleteCustomJumpscareAsync(
        Guid itemId,
        string eventId,
        CancellationToken cancellationToken)
    {
        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item is null || (item is not Movie && item is not Episode))
        {
            return null;
        }

        await _cache.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        bool removed = await _overrides.RemoveCustomEventAsync(itemId, eventId, cancellationToken).ConfigureAwait(false);
        if (removed)
        {
            await RegenerateItemSubtitlesAsync(item, cancellationToken).ConfigureAwait(false);
        }

        return BuildItemDetailDto(item);
    }

    private async Task RegenerateItemSubtitlesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return;
        }

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        _cache.TryGetCachedEntry(item.Id, out ScanCacheEntry? cached);
        ItemOverrideEntry? overrideEntry = _overrides.GetOverride(item.Id);

        List<JumpscareEvent> effectiveEvents = JumpscareOverrideService.MergeEffectiveEvents(
            cached,
            overrideEntry,
            config.MajorScaresOnly,
            config.DeleteMinorScares,
            config.TrustFfmpegOverApi);
        JumpscareSource primarySource = cached?.Source ?? JumpscareSource.None;
        if (primarySource == JumpscareSource.None && effectiveEvents.Any(e => e.Source == JumpscareSource.ManualCustom))
        {
            primarySource = JumpscareSource.ManualCustom;
        }

        var lookup = new JumpscareLookupResult
        {
            Source = primarySource,
            Events = effectiveEvents,
            ExpectedRuntimeMinutes = cached?.ExpectedRuntimeMinutes,
            SourceUrl = cached?.SourceUrl
        };

        SubtitleGenerationOutcome outcome = await _subtitleService
            .GenerateSubtitlesAsync(item, lookup, config, cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(outcome.StandalonePath) ||
            !string.IsNullOrWhiteSpace(outcome.MergedPath) ||
            outcome.DeletedExistingFiles)
        {
            QueueSubtitleRefresh(item);
        }

        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(item.Path);
        var updatedEntry = new ScanCacheEntry
        {
            ItemId = item.Id,
            ItemName = FormatDisplayName(item),
            MediaPath = item.Path,
            MediaLastWriteUtc = lastWriteUtc,
            ScannedUtc = cached?.ScannedUtc ?? DateTime.UtcNow,
            Source = primarySource,
            ScareCount = effectiveEvents.Count,
            EnabledScareCount = effectiveEvents.Count(e => e.Enabled),
            HasStoredEvents = cached?.HasStoredEvents ?? true,
            ScannedEvents = cached?.ScannedEvents ?? [],
            ExpectedRuntimeMinutes = cached?.ExpectedRuntimeMinutes,
            SourceUrl = cached?.SourceUrl,
            StandaloneSubtitlePath = outcome.StandalonePath,
            MergedSubtitlePath = outcome.MergedPath,
            StatusMessage = outcome.Note ?? (effectiveEvents.Count == 0 ? "No jumpscares detected." : "OK")
        };

        await _cache.UpsertAsync(updatedEntry, cancellationToken).ConfigureAwait(false);
    }

    private (bool IsScanned, bool NeedsBackfill, JumpscareSource PrimarySource, int TotalScares, int EnabledScares, int DiscrepancyCount, bool HasCustomizations)
        SummarizeItemState(Guid itemId)
    {
        bool isScanned = _cache.TryGetCachedEntry(itemId, out ScanCacheEntry? cached) && cached is not null;
        ItemOverrideEntry? ov = _overrides.GetOverride(itemId);
        bool hasCustom = _overrides.HasCustomizations(itemId);

        if (!isScanned && ov is null)
        {
            return (false, false, JumpscareSource.None, 0, 0, 0, false);
        }

        bool needsBackfill = isScanned && cached!.ScareCount > 0 && !cached.HasStoredEvents;
        if (needsBackfill)
        {
            int customCount = ov?.CustomEvents.Count ?? 0;
            int customEnabled = ov?.CustomEvents.Count(e => e.Enabled) ?? 0;
            return (true, true, cached!.Source, cached.ScareCount + customCount, cached.ScareCount + customEnabled, 0, hasCustom);
        }

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        List<JumpscareEvent> effective = JumpscareOverrideService.MergeEffectiveEvents(
            cached,
            ov,
            config.MajorScaresOnly,
            config.DeleteMinorScares,
            config.TrustFfmpegOverApi);
        JumpscareSource primarySource = cached?.Source ?? JumpscareSource.None;
        if (primarySource == JumpscareSource.None && effective.Any(e => e.Source == JumpscareSource.ManualCustom))
        {
            primarySource = JumpscareSource.ManualCustom;
        }

        return (
            isScanned,
            false,
            primarySource,
            effective.Count,
            effective.Count(e => e.Enabled),
            effective.Count(e => e.AudioVerification == AudioVerificationStatus.Discrepancy),
            hasCustom);
    }

    private ItemJumpscareDetailDto BuildItemDetailDto(BaseItem item)
    {
        bool isScanned = _cache.TryGetCachedEntry(item.Id, out ScanCacheEntry? cached) && cached is not null;
        ItemOverrideEntry? ov = _overrides.GetOverride(item.Id);
        bool needsBackfill = isScanned && cached!.ScareCount > 0 && !cached.HasStoredEvents;

        PluginConfiguration config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        List<JumpscareEvent> effective = JumpscareOverrideService.MergeEffectiveEvents(
            cached,
            ov,
            config.MajorScaresOnly,
            config.DeleteMinorScares,
            config.TrustFfmpegOverApi);
        JumpscareSource primarySource = cached?.Source ?? JumpscareSource.None;
        if (primarySource == JumpscareSource.None && effective.Any(e => e.Source == JumpscareSource.ManualCustom))
        {
            primarySource = JumpscareSource.ManualCustom;
        }

        Episode? ep = item as Episode;

        return new ItemJumpscareDetailDto
        {
            ItemId = item.Id,
            DisplayName = FormatDisplayName(item),
            IsEpisode = ep is not null,
            SeriesName = ep?.Series?.Name ?? ep?.SeriesName,
            SeasonNumber = ep?.ParentIndexNumber,
            EpisodeNumber = ep?.IndexNumber,
            Year = item.ProductionYear ?? ep?.Series?.ProductionYear,
            RuntimeMinutes = item.RunTimeTicks.HasValue
                ? Math.Round(TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalMinutes, 1)
                : null,
            IsScanned = isScanned,
            NeedsEventBackfill = needsBackfill,
            ScannedUtc = cached?.ScannedUtc,
            PrimarySource = primarySource.ToString(),
            PrimarySourceDisplay = primarySource.ToDisplayName(),
            StandaloneSubtitlePath = cached?.StandaloneSubtitlePath,
            MergedSubtitlePath = cached?.MergedSubtitlePath,
            StatusMessage = cached?.StatusMessage,
            DiscrepancyCount = effective.Count(e => e.AudioVerification == AudioVerificationStatus.Discrepancy),
            Events = effective.Select(e =>
            {
                TimestampPreference pref = TimestampPreference.Default;
                if (ov?.EventTimestampPreferences is not null)
                {
                    ov.EventTimestampPreferences.TryGetValue(e.Id, out pref);
                }

                bool usingFfmpeg = e.AudioVerification == AudioVerificationStatus.Discrepancy &&
                                   e.AudioMatchedTimestamp.HasValue &&
                                   (pref == TimestampPreference.Ffmpeg ||
                                    (pref == TimestampPreference.Default && config.TrustFfmpegOverApi));

                return new JumpscareEventDto
                {
                    Id = e.Id,
                    TimestampSeconds = Math.Round(e.Timestamp.TotalSeconds, 2),
                    FormattedTime = TitleNormalizer.FormatTimestamp(e.Timestamp),
                    Source = e.Source.ToString(),
                    SourceDisplay = e.Source.ToDisplayName(),
                    Severity = e.Severity.ToString(),
                    Description = e.Description,
                    CustomPrompt = e.CustomPrompt,
                    Confidence = e.Confidence.HasValue ? Math.Round(e.Confidence.Value * 100.0, 0) : null,
                    Enabled = e.Enabled,
                    IsCustom = e.Source == JumpscareSource.ManualCustom,
                    AudioVerification = e.AudioVerification.ToString(),
                    ApiFormattedTime = e.ApiOriginalTimestamp.HasValue ? TitleNormalizer.FormatTimestamp(e.ApiOriginalTimestamp.Value) : null,
                    AudioFormattedTime = e.AudioMatchedTimestamp.HasValue ? TitleNormalizer.FormatTimestamp(e.AudioMatchedTimestamp.Value) : null,
                    AudioOffsetSeconds = e.AudioOffsetSeconds,
                    UsingFfmpegTimestamp = usingFfmpeg,
                    SelectedTimestampSource = usingFfmpeg ? "Ffmpeg" : "Api",
                    TimestampPreference = pref.ToString()
                };
            }).ToList()
        };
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
