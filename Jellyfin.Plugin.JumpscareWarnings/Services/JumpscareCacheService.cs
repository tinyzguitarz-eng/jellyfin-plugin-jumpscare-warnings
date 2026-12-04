using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Services;

/// <summary>
/// Thread-safe persistent JSON cache tracking which media items have already been scanned
/// so scheduled runs skip unchanged files cleanly.
/// </summary>
public sealed class JumpscareCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<JumpscareCacheService> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private ConcurrentDictionary<Guid, ScanCacheEntry> _entries = new();
    private bool _loaded;

    public JumpscareCacheService(ILogger<JumpscareCacheService> logger)
    {
        _logger = logger;
    }

    private static string? CacheFilePath =>
        Plugin.Instance?.DataFolderPath is { Length: > 0 } dir
            ? Path.Combine(dir, "scan-cache.json")
            : null;

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return;
        }

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            string? path = CacheFilePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                    var list = JsonSerializer.Deserialize<List<ScanCacheEntry>>(json, JsonOptions);
                    if (list is not null)
                    {
                        _entries = new ConcurrentDictionary<Guid, ScanCacheEntry>(
                            list.ToDictionary(e => e.ItemId, e => e));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not load scan-cache.json; starting with an empty cache.");
                }
            }

            _loaded = true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public bool TryGetCachedEntry(Guid itemId, out ScanCacheEntry? entry)
    {
        return _entries.TryGetValue(itemId, out entry);
    }

    public bool TryGetFreshEntry(Guid itemId, string mediaPath, DateTime mediaLastWriteUtc, out ScanCacheEntry? entry)
    {
        if (_entries.TryGetValue(itemId, out ScanCacheEntry? existing) &&
            string.Equals(existing.MediaPath, mediaPath, StringComparison.Ordinal) &&
            existing.MediaLastWriteUtc == mediaLastWriteUtc)
        {
            // Legacy v1.0.0.0 entries stored ScareCount without ScannedEvents; allow backfill on rescan
            if (existing.ScareCount > 0 && !existing.HasStoredEvents)
            {
                entry = null;
                return false;
            }

            // Verify generated files still exist if we previously produced them
            bool standaloneOk = string.IsNullOrWhiteSpace(existing.StandaloneSubtitlePath) || File.Exists(existing.StandaloneSubtitlePath);
            bool mergedOk = string.IsNullOrWhiteSpace(existing.MergedSubtitlePath) || File.Exists(existing.MergedSubtitlePath);
            if (standaloneOk && mergedOk)
            {
                entry = existing;
                return true;
            }
        }

        entry = null;
        return false;
    }

    public List<ScanCacheEntry> GetAllEntries()
    {
        return _entries.Values.ToList();
    }

    public List<ScanCacheEntry> GetEntriesNeedingBackfill()
    {
        return _entries.Values
            .Where(e => e.ScareCount > 0 && !e.HasStoredEvents)
            .ToList();
    }

    public async Task UpsertAsync(ScanCacheEntry entry, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        _entries[entry.ItemId] = entry;
        await PersistAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertBatchAsync(IEnumerable<ScanCacheEntry> entries, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        bool any = false;
        foreach (ScanCacheEntry entry in entries)
        {
            _entries[entry.ItemId] = entry;
            any = true;
        }

        if (any)
        {
            await PersistAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _entries.Clear();
            _loaded = true;
            string? path = CacheFilePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ScanCacheStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var values = _entries.Values.ToList();
        return new ScanCacheStats
        {
            TotalScanned = values.Count,
            TotalWithScares = values.Count(v => v.ScareCount > 0),
            WhenJumpScareMatches = values.Count(v => v.Source == JumpscareSource.WhenJumpScare),
            WheresTheJumpMatches = values.Count(v => v.Source == JumpscareSource.WheresTheJump),
            CustomJsonMatches = values.Count(v => v.Source == JumpscareSource.CustomJson),
            AudioFallbackMatches = values.Count(v => v.Source == JumpscareSource.AudioAnalysis),
            TotalSubtitlesGenerated = values.Sum(v =>
                (!string.IsNullOrWhiteSpace(v.StandaloneSubtitlePath) ? 1 : 0) +
                (!string.IsNullOrWhiteSpace(v.MergedSubtitlePath) ? 1 : 0)),
            LastScannedUtc = values.Count > 0 ? values.Max(v => v.ScannedUtc) : null
        };
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        string? path = CacheFilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = path + ".tmp";
            string json = JsonSerializer.Serialize(_entries.Values.OrderBy(e => e.ItemName).ToList(), JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist scan-cache.json");
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
