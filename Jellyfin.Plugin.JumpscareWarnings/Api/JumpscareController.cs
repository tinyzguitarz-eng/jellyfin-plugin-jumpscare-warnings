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

    [HttpGet("Catalog")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<CatalogResponseDto>> GetCatalog(CancellationToken cancellationToken)
    {
        CatalogResponseDto catalog = await _scanner.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        return Ok(catalog);
    }

    [HttpGet("Item/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemJumpscareDetailDto>> GetItemDetail(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        ItemJumpscareDetailDto? detail = await _scanner.GetItemDetailAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            return NotFound("Movie or episode not found.");
        }

        return Ok(detail);
    }

    [HttpPost("Item/{itemId:guid}/Scan")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemJumpscareDetailDto>> ScanItemDetail(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        ScanCacheEntry? scanned = await _scanner.ScanItemByIdAsync(
            itemId,
            force: true,
            cancellationToken,
            bypassEligibility: true).ConfigureAwait(false);

        if (scanned is null)
        {
            return NotFound("Movie or episode not found on disk.");
        }

        ItemJumpscareDetailDto? detail = await _scanner.GetItemDetailAsync(itemId, cancellationToken).ConfigureAwait(false);
        return detail is null ? NotFound() : Ok(detail);
    }

    [HttpPut("Item/{itemId:guid}/Events")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemJumpscareDetailDto>> SaveItemEvents(
        [FromRoute] Guid itemId,
        [FromBody] SaveItemEditsRequest request,
        CancellationToken cancellationToken)
    {
        ItemJumpscareDetailDto? detail = await _scanner.SaveItemEditsAsync(itemId, request, cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            return NotFound("Movie or episode not found.");
        }

        return Ok(detail);
    }

    [HttpPost("Item/{itemId:guid}/Custom")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemJumpscareDetailDto>> AddCustomJumpscare(
        [FromRoute] Guid itemId,
        [FromBody] AddCustomJumpscareRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            ItemJumpscareDetailDto? detail = await _scanner.AddCustomJumpscareAsync(itemId, request, cancellationToken).ConfigureAwait(false);
            if (detail is null)
            {
                return NotFound("Movie or episode not found.");
            }

            return Ok(detail);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpDelete("Item/{itemId:guid}/Custom/{eventId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemJumpscareDetailDto>> DeleteCustomJumpscare(
        [FromRoute] Guid itemId,
        [FromRoute] string eventId,
        CancellationToken cancellationToken)
    {
        ItemJumpscareDetailDto? detail = await _scanner.DeleteCustomJumpscareAsync(itemId, eventId, cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            return NotFound("Movie or episode not found.");
        }

        return Ok(detail);
    }

    [HttpPost("SyncMajorMinorMode")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> SyncMajorMinorMode(CancellationToken cancellationToken)
    {
        int updatedCount = await _scanner.SyncMajorMinorSettingsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { UpdatedCount = updatedCount });
    }

    [HttpPost("ReapplyAudioTuning")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> ReapplyAudioTuning(CancellationToken cancellationToken)
    {
        int updatedCount = await _scanner.ReapplyAudioTuningAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { UpdatedCount = updatedCount });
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

    [HttpPost("ScanBatch")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<BatchScanStatusDto> StartBatchScan([FromBody] ScanBatchRequest request)
    {
        if (request?.ItemIds is null || request.ItemIds.Count == 0)
        {
            return BadRequest(new { message = "No items selected." });
        }

        BatchScanStatusDto status = _scanner.StartBatchScan(request.ItemIds);
        return Accepted(status);
    }

    [HttpGet("ScanBatchStatus")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<BatchScanStatusDto> GetBatchScanStatus()
    {
        return Ok(_scanner.GetBatchScanStatus());
    }

    [HttpPost("CancelBatch")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<BatchScanStatusDto> CancelBatchScan()
    {
        return Ok(_scanner.CancelBatchScan());
    }
}
