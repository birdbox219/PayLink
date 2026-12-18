using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Api.Observability;
using PayLink.Api.Payments;
using PayLink.Application.Accounts;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/payments")]
public sealed class PaymentsController(IResourceReadService resourceRead, PayLinkTelemetry telemetry) : ControllerBase
{
    [HttpPost]
    [Authorize(Roles = "Customer")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> CreateCustomerPayment(
        [FromBody] AuthorizePaymentRequest request,
        [FromServices] PaymentAuthorizationService authorizationService,
        [FromServices] PaymentDispatchSignal dispatchSignal,
        CancellationToken cancellationToken) =>
        AuthorizeCoreAsync(
            PaymentChannel.Direct,
            request,
            authorizationService,
            dispatchSignal,
            cancellationToken);

    [HttpPost("/api/agent/payments")]
    [Authorize(Roles = "Agent")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> CreateAgentPayment(
        [FromBody] AuthorizePaymentRequest request,
        [FromServices] PaymentAuthorizationService authorizationService,
        [FromServices] PaymentDispatchSignal dispatchSignal,
        CancellationToken cancellationToken) =>
        AuthorizeCoreAsync(
            PaymentChannel.RetailAgent,
            request,
            authorizationService,
            dispatchSignal,
            cancellationToken);

    private async Task<IActionResult> AuthorizeCoreAsync(
        PaymentChannel channel,
        AuthorizePaymentRequest request,
        PaymentAuthorizationService authorizationService,
        PaymentDispatchSignal dispatchSignal,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actorId))
        {
            return Forbid();
        }

        var idempotencyKey = Request.Headers["Idempotency-Key"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Idempotency-Key header is required.",
                extensions: new Dictionary<string, object?> { ["code"] = "missing_idempotency_key" });
        }

        if (string.IsNullOrWhiteSpace(request.QuoteId)
            || !BillsController.TryParseEgpDecimal(request.AuthorizedTotal, out var authorizedTotal)
            || !string.Equals(request.Currency?.Trim(), "EGP", StringComparison.OrdinalIgnoreCase))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "QuoteId, valid 2-decimal EGP AuthorizedTotal, and Currency='EGP' are required.",
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }

        if (channel == PaymentChannel.RetailAgent && string.IsNullOrWhiteSpace(request.BuyerPhone))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "BuyerPhone is required for retail agent payments.",
                extensions: new Dictionary<string, object?> { ["code"] = "buyer_phone_required" });
        }

        try
        {
            var result = await authorizationService.AuthorizeAsync(
                new AuthorizePaymentCommand(
                    ActorId: actorId.ToString("D"),
                    Channel: channel,
                    IdempotencyKey: idempotencyKey,
                    QuoteId: request.QuoteId,
                    AuthorizedTotal: authorizedTotal,
                    Currency: "EGP",
                    BuyerPhone: request.BuyerPhone,
                    CorrelationId: HttpContext.TraceIdentifier),
                cancellationToken);

            if (result.StatusCode == StatusCodes.Status202Accepted)
            {
                dispatchSignal.Enqueue(result.PaymentReference);
            }

            if (result.StatusCode == 429)
            {
                using var body = JsonDocument.Parse(result.ResponseBody);
                if (body.RootElement.TryGetProperty("retryAfterSeconds", out var retry))
                    Response.Headers.RetryAfter = retry.GetInt32().ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(result.Location))
            {
                Response.Headers.Location = result.Location;
            }

            telemetry.RecordAuthorization(channel.ToString(), result.StatusCode);
            return new ContentResult
            {
                StatusCode = result.StatusCode,
                Content = result.ResponseBody,
                ContentType = "application/json"
            };
        }
        catch (IdempotencyConflictException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "idempotency_conflict" });
        }
        catch (ArgumentException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }
    }

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PaymentResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListMyPayments(CancellationToken cancellationToken, [FromQuery] int pageSize = 50, [FromQuery] Guid? cursor = null)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        if (pageSize is < 1 or > 100) return BadRequest("Page size must be between 1 and 100.");
        try
        {
            var payments = await resourceRead.ListMyPaymentsAsync(userId, cancellationToken, pageSize + 1, cursor);
            if (payments.Count > pageSize) Response.Headers["X-Next-Cursor"] = payments[pageSize - 1].PaymentId.ToString();
            return Ok(payments.Take(pageSize).Select(PaymentResponse.From).ToArray());
        }
        catch (ArgumentException) { return BadRequest("Invalid payment cursor."); }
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
}

[ApiController]
[Authorize(Roles = "Support,Admin")]
[Route("api/support/payments")]
public sealed class SupportPaymentsController(IResourceReadService resourceRead) : ControllerBase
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
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTimeline(
        string reference,
        [FromServices] PaymentTimelineAndDisputeService timelineService,
        CancellationToken cancellationToken)
    {
        var timeline = await timelineService.GetSupportTimelineAsync(reference, cancellationToken);
        return timeline is null
            ? Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Payment was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = "payment_not_found" })
            : Ok(timeline);
    }
}

public sealed record AuthorizePaymentRequest(
    string QuoteId,
    JsonElement AuthorizedTotal,
    string Currency,
    string? BuyerPhone = null);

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
    DateTimeOffset CreatedAt, string? ExternalReference)
{
    public string? FailureReason => State switch
    {
        "Failed" or "Refunded" => "The biller refused the payment. The hold was released.",
        "Rejected" => "Authorization declined before funds were held.",
        _ => null
    };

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
            payment.CreatedAt, payment.ExternalReference);
}
