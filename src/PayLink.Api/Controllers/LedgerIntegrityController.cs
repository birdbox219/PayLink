using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/reports/ledger-integrity")]
public sealed class LedgerIntegrityController(ILedgerIntegrityJob job) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<LedgerIntegrityReport>> Run([FromQuery] DateOnly businessDate, CancellationToken ct)
    {
        if (businessDate == default || businessDate == DateOnly.MaxValue)
            return BadRequest("Supply a Cairo businessDate in yyyy-MM-dd format.");

        return await job.RunAsync(businessDate, ct);
    }
}
