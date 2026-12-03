using System.Net.Mime;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Jellyfin.Plugin.JumpscareWarnings.Services;
using Jellyfin.Plugin.JumpscareWarnings.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JumpscareWarnings.Api;

[ApiController]
[Route("JumpscareWarnings")]
[Authorize(Policy = "RequiresElevation")]
[Produces(MediaTypeNames.Application.Json)]
public sealed class JumpscareController : ControllerBase
{
    private readonly JumpscareCacheService _cache;
    private readonly JumpscareScannerService _scanner;
    private readonly ITaskManager _taskManager;

    public JumpscareController(
        JumpscareCacheService cache,
        JumpscareScannerService scanner,
        ITaskManager taskManager)
    {
        _cache = cache;
        _scanner = scanner;
        _taskManager = taskManager;
    }

    [HttpGet("Stats")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ScanCacheStats>> GetStats(CancellationToken cancellationToken)
    {
        ScanCacheStats stats = await _cache.GetStatsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(stats);
    }

    [HttpPost("ClearCache")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> ClearCache(CancellationToken cancellationToken)
    {
        await _cache.ClearAsync(cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    [HttpPost("ScanNow")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public ActionResult TriggerScanNow()
    {
        IScheduledTaskWorker? worker = _taskManager.ScheduledTasks
            .FirstOrDefault(t => string.Equals(t.ScheduledTask.Key, ScanJumpscaresScheduledTask.TaskKey, StringComparison.OrdinalIgnoreCase));

        if (worker is null)
        {
            return NotFound("Scheduled task not registered.");
        }

        _taskManager.Execute(worker, new TaskOptions());
        return Accepted();
    }

    [HttpPost("ScanItem/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ScanCacheEntry>> ScanSingleItem(
        [FromRoute] Guid itemId,
        [FromQuery] bool force = true,
        CancellationToken cancellationToken = default)
    {
        ScanCacheEntry? entry = await _scanner.ScanItemByIdAsync(itemId, force, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return NotFound("Item not found or excluded by current library/genre filters.");
        }

        return Ok(entry);
    }
}
