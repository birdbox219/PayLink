using System.Globalization;
using System.Text.Json;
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
    [ProducesResponseType<BillInquiryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Inquire(BillInquiryRequest request, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.BillerCode)
            || string.IsNullOrWhiteSpace(request.ServiceCode)
            || string.IsNullOrWhiteSpace(request.AccountReference))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "BillerCode, ServiceCode, and AccountReference are required.",
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }

        decimal? declaredPrincipal = null;
        if (request.DeclaredPrincipal is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } rawPrincipal)
        {
            if (!TryParseEgpDecimal(rawPrincipal, out var parsedPrincipal))
            {
                return Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Principal must be a valid EGP amount with at most two decimal places.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid_amount_precision" });
            }

            declaredPrincipal = parsedPrincipal;
        }

        var channel = User.IsInRole("Agent") ? PaymentChannel.RetailAgent : PaymentChannel.Direct;

        try
        {
            var quote = await inquiryService.InquireAsync(
                new BillInquiryCommand(
                    PayerId: userId.ToString("D"),
                    Channel: channel,
                    BillerCode: request.BillerCode,
                    ServiceCode: request.ServiceCode,
                    AccountReference: request.AccountReference,
                    DeclaredPrincipal: declaredPrincipal),
                cancellationToken);

            return Ok(BillInquiryResponse.From(quote));
        }
        catch (InvalidInquiryInputException ex)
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
                extensions: new Dictionary<string, object?> { ["code"] = "biller_unavailable" });
        }
        catch (ArgumentException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }
    }

    internal static bool TryParseEgpDecimal(JsonElement element, out decimal value)
    {
        value = 0m;
        if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return false;
        // Check supplied digits before decimal parsing can round or underflow.
        var text = element.ValueKind == JsonValueKind.String ? element.GetString()?.Trim() : element.GetRawText();
        if (string.IsNullOrEmpty(text)) return false;
        var point = text.IndexOf('.');
        if (point >= 0 && text.Length - point - 1 > 2)
            return false;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out value))
            return false;

        return value > 0m && EgpMoney.GetScale(value) <= 2;
    }
}

public sealed record BillInquiryRequest(
    string BillerCode,
    string ServiceCode,
    string AccountReference,
    JsonElement? DeclaredPrincipal = null);

public sealed record BillInquiryResponse(
    string QuoteId,
    string Channel,
    string BillerCode,
    string ServiceCode,
    string AccountReference,
    string? InvoiceId,
    string? BillingPeriod,
    string Principal,
    string Fee,
    string Total,
    string Commission,
    string Currency,
    string PricingVersion,
    DateTimeOffset ExpiresAtUtc)
{
    public bool Unverified => BillerCode == "netco";

    internal static BillInquiryResponse From(Quote quote) =>
        new(
            quote.QuoteId,
            quote.Channel.ToString(),
            quote.BillerCode,
            quote.ServiceCode,
            quote.AccountReference,
            quote.InvoiceId,
            quote.BillingPeriod,
            quote.Principal.ToString("F2", CultureInfo.InvariantCulture),
            quote.Fee.ToString("F2", CultureInfo.InvariantCulture),
            quote.Total.ToString("F2", CultureInfo.InvariantCulture),
            quote.Commission.ToString("F2", CultureInfo.InvariantCulture),
            quote.Currency,
            quote.PricingVersion,
            quote.ExpiresAtUtc);
}
