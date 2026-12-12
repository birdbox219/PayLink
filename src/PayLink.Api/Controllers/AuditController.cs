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
        CancellationToken cancellationToken = default)
    {
        var events = await resourceRead.ListAuditEventsAsync(limit, cancellationToken);
        return Ok(events);
    }
}
