using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/bills")]
public sealed class BillsController(BillInquiryService inquiryService) : ControllerBase
{
    [HttpPost("inquire")]
    [ProducesResponseType<BillInquiryQuoteResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Inquire(
        [FromBody] BillInquiryRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actorId))
        {
            return Forbid();
        }

        var channel = User.IsInRole("Agent")
            ? PaymentChannel.RetailAgent
            : PaymentChannel.Direct;

        try
        {
            var quote = await inquiryService.InquireAsync(
                new BillInquiryCommand(
                    actorId.ToString("D"),
                    channel,
                    request.BillerCode,
                    request.ServiceCode,
                    request.AccountReference,
                    request.DeclaredPrincipal),
                cancellationToken);

            return Ok(BillInquiryQuoteResponse.From(quote));
        }
        catch (InvalidInquiryInputException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_inquiry_input" });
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
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_inquiry_input" });
        }
        catch (ServiceUnavailableForInquiryException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "biller_inquiry_unavailable" });
        }
    }
}

public sealed record BillInquiryRequest(
    string BillerCode,
    string ServiceCode,
    string AccountReference,
    decimal? DeclaredPrincipal = null);

public sealed record BillInquiryQuoteResponse(
    string QuoteId,
    string BillerCode,
    string ServiceCode,
    string AccountReference,
    string? InvoiceId,
    string? BillingPeriod,
    decimal Principal,
    decimal Fee,
    decimal Total,
    decimal Commission,
    string Currency,
    string PricingVersion,
    string RuleVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public static BillInquiryQuoteResponse From(Quote quote) =>
        new(
            quote.QuoteId,
            quote.BillerCode,
            quote.ServiceCode,
            quote.AccountReference,
            quote.InvoiceId,
            quote.BillingPeriod,
            quote.Principal,
            quote.Fee,
            quote.Total,
            quote.Commission,
            quote.Currency,
            quote.PricingVersion,
            quote.RuleVersion,
            quote.CreatedAtUtc,
            quote.ExpiresAtUtc);
}
