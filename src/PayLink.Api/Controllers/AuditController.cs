using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Auditor,Admin")]
[Route("api/audit")]
public sealed class AuditController(IResourceReadService resourceRead) : ControllerBase
{
    [HttpGet("events")]
    [ProducesResponseType<IReadOnlyList<AuditEventView>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<AuditEventView>>> ListEvents(
        [FromQuery] int limit = 25,
        [FromQuery] DateTimeOffset? fromUtc = null,
        [FromQuery] DateTimeOffset? toUtc = null,
        [FromQuery] string? entityType = null,
        [FromQuery] string? entityRef = null,
        [FromQuery] string? correlationId = null,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (fromUtc >= toUtc) return BadRequest("fromUtc must precede toUtc.");
        LedgerCursor? position = null;
        if (cursor is not null && (cursor.Length > 128 || !LedgerCursor.TryDecode(cursor, out position)))
            return BadRequest("Invalid audit cursor.");

        var filter = new AuditFilter(fromUtc?.ToUniversalTime(), toUtc?.ToUniversalTime(),
            entityType, entityRef, correlationId, position?.TimestampUtc, position?.JournalId);
        var events = await resourceRead.ListAuditEventsAsync(limit, cancellationToken, filter);
        // Preserve the existing JSON array contract. A full page may be followed by an empty page.
        if (events.Count == Math.Clamp(limit <= 0 ? 25 : limit, 1, 100))
            Response.Headers["X-Next-Cursor"] = new LedgerCursor(events[^1].AtUtc, events[^1].Id, 1).Encode();
        Response.Headers.CacheControl = "no-store";
        return Ok(events);
    }
}
