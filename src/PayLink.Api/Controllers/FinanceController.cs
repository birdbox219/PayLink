using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Payments;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin")]
public sealed class FinanceController(DailyFinance finance, NetCoBatches batches, OperationsReader operations) : ControllerBase
{
    [HttpGet("reports/daily")]
    public async Task<IActionResult> Daily([FromQuery] DateOnly businessDate, CancellationToken ct)
    {
        if (businessDate == default || businessDate == DateOnly.MaxValue) return BadRequest("Supply a valid Cairo business date.");
        return Ok(new { businessDate, currency = "EGP", billers = await finance.ReadAsync(businessDate, ct) });
    }

    [HttpGet("batches/netco/{businessDate}")]
    [ResponseCache(NoStore = true)]
    public async Task<IActionResult> Export(DateOnly businessDate, CancellationToken ct)
    {
        var file = await batches.GetAsync(businessDate, ct);
        if (file is null) return NotFound();
        Response.Headers["X-Batch-Cutoff"] = file.Cutoff.ToString("O");
        Response.Headers["X-Results-Due"] = file.Due.ToString("O");
        return File(file.Csv, "text/csv", file.BatchId + ".csv");
    }

    [HttpGet("operations")]
    public Task<OperationalStatus> Status(CancellationToken ct) => operations.ReadAsync(ct);
}
