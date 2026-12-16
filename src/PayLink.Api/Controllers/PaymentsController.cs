using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Api.Payments;
using PayLink.Application.Accounts;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/payments")]
public sealed class PaymentsController(
    IResourceReadService resourceRead,
    PaymentAuthorizationService authorizationService,
    PaymentTimelineAndDisputeService disputeService,
    IDisputeCaseStore disputeStore,
    PaymentDispatchSignal dispatchSignal) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PaymentResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListMyPayments(CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var payments = await resourceRead.ListMyPaymentsAsync(userId, cancellationToken);
        return Ok(payments.Select(PaymentResponse.From).ToArray());
    }

    [HttpGet("{reference}")]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyPayment(string reference, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetMyPaymentByReferenceAsync(userId, reference, cancellationToken);
        return result.Status switch
        {
            ResourceReadStatus.Succeeded => Ok(PaymentResponse.From(result.Value!)),
            ResourceReadStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Forbidden.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "forbidden_resource" }),
            _ => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Payment was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "payment_not_found" })
        };
    }

    [HttpPost]
    [Authorize(Roles = "Customer")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public Task<IActionResult> CreateCustomerPayment(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromBody] CreatePaymentRequest request,
        CancellationToken cancellationToken) =>
        AuthorizePaymentAsync(PaymentChannel.Direct, idempotencyKey, request, cancellationToken);

    [HttpPost("~/api/agent/payments")]
    [Authorize(Roles = "Agent")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public Task<IActionResult> CreateAgentPayment(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromBody] CreatePaymentRequest request,
        CancellationToken cancellationToken) =>
        AuthorizePaymentAsync(PaymentChannel.RetailAgent, idempotencyKey, request, cancellationToken);

    [HttpPost("{reference}/refund-requests")]
    [ProducesResponseType<DisputeCaseResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RequestRefund(
        string reference,
        [FromBody] CreateRefundRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        try
        {
            var dispute = await disputeService.RequestDisputeAsync(
                userId.ToString("D"),
                reference,
                request.Reason,
                cancellationToken);
            return CreatedAtAction(
                nameof(GetRefundRequest),
                new { reference },
                DisputeCaseResponse.From(dispute));
        }
        catch (DisputeWorkflowException ex) when (ex.Message.Contains("Only the original payer", StringComparison.OrdinalIgnoreCase))
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.Message);
        }
        catch (DisputeWorkflowException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: ex.Message);
        }
        catch (DisputeWorkflowException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: ex.Message);
        }
    }

    [HttpGet("{reference}/refund-requests")]
    [ProducesResponseType<DisputeCaseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRefundRequest(string reference, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var read = await resourceRead.GetMyPaymentByReferenceAsync(userId, reference, cancellationToken);
        if (read.Status == ResourceReadStatus.Forbidden)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, title: read.ErrorMessage ?? "Forbidden.");
        }

        if (read.Status != ResourceReadStatus.Succeeded)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Payment was not found.");
        }

        var dispute = await disputeStore.FindActiveOrApprovedForPaymentAsync(reference, cancellationToken);
        return dispute is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "No refund request found for this payment.")
            : Ok(DisputeCaseResponse.From(dispute));
    }

    [HttpPost("~/api/agent/refund-requests/{disputeId}/cash-return")]
    [Authorize(Roles = "Agent")]
    [ProducesResponseType<DisputeCaseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AcknowledgeCashReturn(string disputeId, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var agentId))
        {
            return Forbid();
        }

        try
        {
            var dispute = await disputeService.AcknowledgeRetailCashReturnAsync(
                disputeId,
                agentId.ToString("D"),
                cancellationToken);
            return Ok(DisputeCaseResponse.From(dispute));
        }
        catch (DisputeWorkflowException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
    }

    private async Task<IActionResult> AuthorizePaymentAsync(
        PaymentChannel channel,
        string? idempotencyKey,
        CreatePaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actorId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Idempotency-Key header is required.",
                extensions: new Dictionary<string, object?> { ["code"] = "missing_idempotency_key" });
        }

        try
        {
            var response = await authorizationService.AuthorizeAsync(
                new AuthorizePaymentCommand(
                    actorId.ToString("D"),
                    channel,
                    idempotencyKey.Trim(),
                    request.QuoteId,
                    request.AuthorizedTotal,
                    request.Currency,
                    request.BuyerPhone,
                    HttpContext.TraceIdentifier),
                cancellationToken);

            if (response.StatusCode == StatusCodes.Status202Accepted)
            {
                dispatchSignal.Notify();
            }

            if (!string.IsNullOrWhiteSpace(response.Location))
            {
                Response.Headers.Location = response.Location;
            }

            return new ContentResult
            {
                StatusCode = response.StatusCode,
                Content = response.ResponseBody,
                ContentType = response.ContentType
            };
        }
        catch (IdempotencyConflictException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "idempotency_conflict" });
        }
        catch (InvalidOperationException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "domain_validation_failed" });
        }
        catch (ArgumentException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_payment_request" });
        }
    }
}

[ApiController]
[Authorize(Roles = "Support,Admin")]
[Route("api/support/payments")]
public sealed class SupportPaymentsController(
    IResourceReadService resourceRead,
    PaymentTimelineAndDisputeService disputeService) : ControllerBase
{
    [HttpGet("{reference}")]
    [ProducesResponseType<PaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPayment(string reference, CancellationToken cancellationToken)
    {
        var result = await resourceRead.GetSupportPaymentByReferenceAsync(reference, cancellationToken);
        return result.Status == ResourceReadStatus.Succeeded
            ? Ok(PaymentResponse.From(result.Value!))
            : Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Payment was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "payment_not_found" });
    }

    [HttpGet("{reference}/timeline")]
    [ProducesResponseType<PaymentTimelineView>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPaymentTimeline(string reference, CancellationToken cancellationToken)
    {
        var timeline = await disputeService.GetSupportTimelineAsync(reference, cancellationToken);
        return timeline is null
            ? Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Payment was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = "payment_not_found" })
            : Ok(timeline);
    }

    [HttpPost("~/api/support/refund-requests/{disputeId}/approve")]
    [ProducesResponseType<DisputeCaseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ApproveRefund(
        string disputeId,
        [FromBody] DisputeDecisionRequest request,
        CancellationToken cancellationToken)
    {
        var actorId = AccountsKycController.TryGetActorId(User, out var uid) ? uid.ToString("D") : "support";
        try
        {
            var resolved = await disputeService.ApproveDisputeAsync(disputeId, actorId, request.Reason, cancellationToken);
            return Ok(DisputeCaseResponse.From(resolved));
        }
        catch (DisputeWorkflowException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
    }

    [HttpPost("~/api/support/refund-requests/{disputeId}/decline")]
    [ProducesResponseType<DisputeCaseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeclineRefund(
        string disputeId,
        [FromBody] DisputeDecisionRequest request,
        CancellationToken cancellationToken)
    {
        var actorId = AccountsKycController.TryGetActorId(User, out var uid) ? uid.ToString("D") : "support";
        try
        {
            var resolved = await disputeService.DeclineDisputeAsync(disputeId, actorId, request.Reason, cancellationToken);
            return Ok(DisputeCaseResponse.From(resolved));
        }
        catch (DisputeWorkflowException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
    }
}

public sealed record CreatePaymentRequest(
    string QuoteId,
    decimal AuthorizedTotal,
    string Currency = "EGP",
    string? BuyerPhone = null);

public sealed record CreateRefundRequest(string Reason);

public sealed record DisputeDecisionRequest(string Reason);

public sealed record DisputeCaseResponse(
    string DisputeId,
    string PaymentReference,
    string RequestedByActorId,
    string Channel,
    decimal RefundAmount,
    string Reason,
    string Status,
    string CashReturnStatus,
    string? RefundReference,
    string? DecidedByActorId,
    string? DecisionReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DecidedAtUtc)
{
    public static DisputeCaseResponse From(CompletedDisputeCase dispute) =>
        new(
            dispute.DisputeId,
            dispute.PaymentReference,
            dispute.RequestedByActorId,
            dispute.Channel.ToString(),
            dispute.RefundAmount,
            dispute.Reason,
            dispute.Status.ToString(),
            dispute.CashReturnStatus.ToString(),
            dispute.RefundReference,
            dispute.DecidedByActorId,
            dispute.DecisionReason,
            dispute.CreatedAtUtc,
            dispute.DecidedAtUtc);
}

public sealed record PaymentResponse(
    Guid PaymentId,
    string Reference,
    Guid OwnerId,
    Guid PayerId,
    Guid? AgentId,
    Guid FundingWalletId,
    string Channel,
    string State,
    DateOnly BusinessDate,
    string Principal,
    string Fee,
    string Total,
    string Commission,
    string Currency,
    DateTimeOffset CreatedAt)
{
    internal static PaymentResponse From(PaymentSummaryView payment) =>
        new(
            payment.PaymentId,
            payment.Reference,
            payment.OwnerId,
            payment.PayerId,
            payment.AgentId,
            payment.FundingWalletId,
            payment.Channel,
            payment.State,
            payment.BusinessDate,
            payment.Principal.ToString("F2", CultureInfo.InvariantCulture),
            payment.Fee.ToString("F2", CultureInfo.InvariantCulture),
            payment.Total.ToString("F2", CultureInfo.InvariantCulture),
            payment.Commission.ToString("F2", CultureInfo.InvariantCulture),
            "EGP",
            payment.CreatedAt);
}
