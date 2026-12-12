using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/payments")]
public sealed class PaymentsController(IResourceReadService resourceRead) : ControllerBase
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
