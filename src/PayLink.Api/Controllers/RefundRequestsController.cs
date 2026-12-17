using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Payments;

namespace PayLink.Api.Controllers;

public sealed record RefundRequest([Required, MaxLength(500)] string Reason);
public sealed record RefundDecision([Required, MaxLength(500)] string Evidence, string? FundingBasis);
public sealed record CashReturn([Required, MaxLength(128)] string CashReturnReference);

[ApiController]
[Route("api")]
public sealed class RefundRequestsController(PaymentTimelineAndDisputeService service, IRefundQueries queries) : ControllerBase
{
    [Authorize(Roles = "Customer,Agent")]
    [HttpPost("payments/{reference}/refund-requests")]
    public Task<IActionResult> Create(string reference, RefundRequest body, CancellationToken ct) =>
        Execute((actor, key) => service.RequestDisputeAsync(actor, reference, body.Reason, key, ct));

    [Authorize(Roles = "Customer,Agent")]
    [HttpGet("payments/{reference}/refund-requests")]
    public async Task<IActionResult> History(string reference, CancellationToken ct)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Unauthorized();
        var cases = await queries.ListAsync(reference, actor.ToString("D"), 0, ct);
        return Ok(cases.Select(View));
    }

    [Authorize(Roles = "Support")]
    [HttpGet("support/refund-requests")]
    public async Task<IActionResult> Pending(CancellationToken ct, [FromQuery, Range(0, int.MaxValue)] int offset = 0)
    {
        var cases = await queries.ListAsync(null, null, offset, ct);
        return Ok(cases.Select(View));
    }

    [Authorize(Roles = "Support")]
    [HttpPost("support/refund-requests/{id}/approve")]
    public Task<IActionResult> Approve(string id, RefundDecision body, CancellationToken ct)
    {
        if (body.FundingBasis is not ("BillerReversal" or "PayLinkRedress"))
            return Task.FromResult<IActionResult>(BadRequest("FundingBasis must be BillerReversal or PayLinkRedress."));
        var funding = Enum.Parse<RefundFunding>(body.FundingBasis);
        return Execute((actor, key) => service.ApproveDisputeAsync(id, actor, body.Evidence, funding, key, ct));
    }

    [Authorize(Roles = "Support")]
    [HttpPost("support/refund-requests/{id}/decline")]
    public Task<IActionResult> Decline(string id, RefundDecision body, CancellationToken ct) =>
        Execute((actor, key) => service.DeclineDisputeAsync(id, actor, body.Evidence, key, ct));

    [Authorize(Roles = "Agent")]
    [HttpPost("agent/refund-requests/{id}/cash-return")]
    public Task<IActionResult> Acknowledge(string id, CashReturn body, CancellationToken ct) =>
        Execute((actor, key) => service.AcknowledgeRetailCashReturnAsync(id, actor, body.CashReturnReference, key, ct));

    private async Task<IActionResult> Execute(Func<string, string, Task<CompletedDisputeCase>> operation)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Unauthorized();
        var keys = Request.Headers["Idempotency-Key"];
        var key = keys.ToString().Trim();
        if (keys.Count != 1 || key.Length is 0 or > 128)
            return BadRequest("Supply a single Idempotency-Key of up to 128 characters.");

        try
        {
            return Ok(View(await operation(actor.ToString("D"), key)));
        }
        catch (DisputeWorkflowException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    private static object View(CompletedDisputeCase item) => new
    {
        item.DisputeId,
        item.PaymentReference,
        item.Reason,
        status = item.Status.ToString(),
        channel = item.Channel.ToString(),
        refundAmount = item.RefundAmount.ToString("F2", CultureInfo.InvariantCulture),
        currency = "EGP",
        item.RefundReference,
        item.FundingBasis,
        cashReturnStatus = item.CashReturnStatus.ToString(),
        item.CashReturnReference,
        item.CreatedAtUtc,
        item.DecidedAtUtc
    };
}
