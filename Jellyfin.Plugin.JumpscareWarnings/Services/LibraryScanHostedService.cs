using System.Threading.Channels;
using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Services;

/// <summary>
/// Watches for newly imported Movies and TV Episodes and automatically generates
/// jumpscare warning subtitles after a brief delay (allowing Jellyfin metadata/TMDB fetch to finish).
/// </summary>
public sealed class LibraryScanHostedService : IHostedService, IDisposable
{
    private static readonly TimeSpan MetadataSettleDelay = TimeSpan.FromSeconds(20);

    private readonly ILibraryManager _libraryManager;
    private readonly JumpscareScannerService _scanner;
    private readonly ILogger<LibraryScanHostedService> _logger;
    private readonly Channel<(Guid ItemId, DateTime EnqueuedUtc)> _queue =
        Channel.CreateUnbounded<(Guid, DateTime)>(new UnboundedChannelOptions { SingleReader = true });

    private CancellationTokenSource? _cts;
    private Task? _workerTask;

    public LibraryScanHostedService(
        ILibraryManager libraryManager,
        JumpscareScannerService scanner,
        ILogger<LibraryScanHostedService> logger)
    {
        _libraryManager = libraryManager;
        _scanner = scanner;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _libraryManager.ItemAdded += OnItemAdded;
        _workerTask = Task.Run(() => ProcessQueueAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _queue.Writer.TryComplete();

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_workerTask is not null)
        {
            try
            {
                await _workerTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation on shutdown.
            }
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        PluginConfiguration? config = Plugin.Instance?.Configuration;
        if (config is null || !config.ScanOnItemAdded)
        {
            return;
        }

        if (e.Item is not Movie && e.Item is not Episode)
        {
            return;
        }

        _queue.Writer.TryWrite((e.Item.Id, DateTime.UtcNow));
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Shortly after startup, backfill any v1.0.0.0 cache entries directly from existing .srt files
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            try
            {
                await _scanner.BackfillLegacySrtEntriesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Startup legacy .srt backfill encountered an error.");
            }

            await foreach ((Guid itemId, DateTime enqueuedUtc) in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                TimeSpan wait = MetadataSettleDelay - (DateTime.UtcNow - enqueuedUtc);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    await _scanner.ScanItemByIdAsync(itemId, force: false, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Auto-scan failed for newly added item {ItemId}.", itemId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Dispose()
    {
        _cts?.Dispose();
    }
}
