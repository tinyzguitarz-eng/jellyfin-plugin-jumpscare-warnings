using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Services;

/// <summary>
/// Thread-safe persistent store for user-authored per-item overrides (disabled scanned scares,
/// edited prompts, and manually added custom jumpscare triggers).
/// Persisted separately from scan-cache.json so clearing the scan cache never wipes user edits.
/// </summary>
public sealed class JumpscareOverrideService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<JumpscareOverrideService> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private ConcurrentDictionary<Guid, ItemOverrideEntry> _overrides = new();
    private bool _loaded;

    public JumpscareOverrideService(ILogger<JumpscareOverrideService> logger)
    {
        _logger = logger;
    }

    private static string? OverridesFilePath =>
        Plugin.Instance?.DataFolderPath is { Length: > 0 } dir
            ? Path.Combine(dir, "item-overrides.json")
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

            string? path = OverridesFilePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                    var list = JsonSerializer.Deserialize<List<ItemOverrideEntry>>(json, JsonOptions);
                    if (list is not null)
                    {
                        _overrides = new ConcurrentDictionary<Guid, ItemOverrideEntry>(
                            list.ToDictionary(e => e.ItemId, e => e));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not load item-overrides.json; starting with empty overrides.");
                }
            }

            _loaded = true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public ItemOverrideEntry? GetOverride(Guid itemId)
    {
        return _overrides.TryGetValue(itemId, out ItemOverrideEntry? entry) ? entry : null;
    }

    public bool HasCustomizations(Guid itemId)
    {
        if (!_overrides.TryGetValue(itemId, out ItemOverrideEntry? entry))
        {
            return false;
        }

        return entry.DisabledEventIds.Count > 0 ||
               entry.EventPromptOverrides.Count > 0 ||
               entry.CustomEvents.Count > 0;
    }

    public async Task ApplyEditsAsync(
        Guid itemId,
        IReadOnlyList<EventEditItem> edits,
        IReadOnlyList<JumpscareEvent> currentScannedEvents,
        CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        ItemOverrideEntry entry = _overrides.GetOrAdd(itemId, id => new ItemOverrideEntry { ItemId = id });
        var customById = entry.CustomEvents.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var scannedIds = currentScannedEvents.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

        foreach (EventEditItem edit in edits)
        {
            if (string.IsNullOrWhiteSpace(edit.Id))
            {
                continue;
            }

            string? trimmedPrompt = string.IsNullOrWhiteSpace(edit.CustomPrompt) ? null : edit.CustomPrompt.Trim();

            if (customById.TryGetValue(edit.Id, out JumpscareEvent? customEv))
            {
                customEv.Enabled = edit.Enabled;
                customEv.CustomPrompt = trimmedPrompt;
            }
            else if (scannedIds.Contains(edit.Id) || edit.Id.StartsWith("scan:", StringComparison.Ordinal))
            {
                if (edit.Enabled)
                {
                    entry.DisabledEventIds.Remove(edit.Id);
                }
                else
                {
                    entry.DisabledEventIds.Add(edit.Id);
                }

                if (trimmedPrompt is not null)
                {
                    entry.EventPromptOverrides[edit.Id] = trimmedPrompt;
                }
                else
                {
                    entry.EventPromptOverrides.Remove(edit.Id);
                }
            }
        }

        entry.UpdatedUtc = DateTime.UtcNow;

        if (entry.DisabledEventIds.Count == 0 &&
            entry.EventPromptOverrides.Count == 0 &&
            entry.CustomEvents.Count == 0)
        {
            _overrides.TryRemove(itemId, out _);
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AddCustomEventAsync(Guid itemId, JumpscareEvent customEvent, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        ItemOverrideEntry entry = _overrides.GetOrAdd(itemId, id => new ItemOverrideEntry { ItemId = id });
        if (string.IsNullOrWhiteSpace(customEvent.Id))
        {
            customEvent.Id = $"custom:{Guid.NewGuid():N}";
        }

        customEvent.Source = JumpscareSource.ManualCustom;
        entry.CustomEvents.Add(customEvent);
        entry.CustomEvents.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        entry.UpdatedUtc = DateTime.UtcNow;

        await PersistAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveCustomEventAsync(Guid itemId, string eventId, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!_overrides.TryGetValue(itemId, out ItemOverrideEntry? entry))
        {
            return false;
        }

        int removed = entry.CustomEvents.RemoveAll(e => string.Equals(e.Id, eventId, StringComparison.Ordinal));
        if (removed == 0)
        {
            return false;
        }

        entry.UpdatedUtc = DateTime.UtcNow;

        if (entry.DisabledEventIds.Count == 0 &&
            entry.EventPromptOverrides.Count == 0 &&
            entry.CustomEvents.Count == 0)
        {
            _overrides.TryRemove(itemId, out _);
        }

        await PersistAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Combines auto-scanned jumpscare events with durable user overrides (enable/disable flags,
    /// custom prompt overrides, and manually added custom triggers) in chronological order.
    /// </summary>
    public static List<JumpscareEvent> MergeEffectiveEvents(
        ScanCacheEntry? cacheEntry,
        ItemOverrideEntry? overrideEntry)
    {
        var merged = new List<JumpscareEvent>();

        if (cacheEntry?.ScannedEvents is { Count: > 0 })
        {
            foreach (JumpscareEvent raw in cacheEntry.ScannedEvents)
            {
                JumpscareEvent ev = raw.Clone();
                if (ev.Source == JumpscareSource.None)
                {
                    ev.Source = cacheEntry.Source;
                }

                if (string.IsNullOrWhiteSpace(ev.Id))
                {
                    ev.Id = JumpscareEvent.CreateScannedId(ev.Source, ev.Timestamp);
                }

                ev.Enabled = !(overrideEntry?.DisabledEventIds.Contains(ev.Id) ?? false);

                if (overrideEntry?.EventPromptOverrides.TryGetValue(ev.Id, out string? promptOverride) == true &&
                    !string.IsNullOrWhiteSpace(promptOverride))
                {
                    ev.CustomPrompt = promptOverride;
                }

                merged.Add(ev);
            }
        }

        if (overrideEntry?.CustomEvents is { Count: > 0 })
        {
            foreach (JumpscareEvent rawCustom in overrideEntry.CustomEvents)
            {
                JumpscareEvent ev = rawCustom.Clone();
                ev.Source = JumpscareSource.ManualCustom;
                if (string.IsNullOrWhiteSpace(ev.Id))
                {
                    ev.Id = $"custom:{Guid.NewGuid():N}";
                }

                merged.Add(ev);
            }
        }

        merged.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return merged;
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        string? path = OverridesFilePath;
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
            string json = JsonSerializer.Serialize(_overrides.Values.OrderBy(e => e.ItemId).ToList(), JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist item-overrides.json");
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
