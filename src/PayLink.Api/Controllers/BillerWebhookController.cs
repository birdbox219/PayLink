using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.BillerIntegration;
using PayLink.Application.Reconciliation;
using PayLink.Infrastructure.BillerIntegration.TopUpNet;

namespace PayLink.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/webhooks")]
public sealed class BillerWebhookController(
    IBillerCallbackInbox inbox,
    BillerCallbackSettlementBridge settlementBridge,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<BillerWebhookController> logger) : ControllerBase
{
    [HttpPost("{billerCode}")]
    [RequestSizeLimit(16_384)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Receive(string billerCode, CancellationToken cancellationToken)
    {
        if (!string.Equals(billerCode, "topupnet", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var secret = configuration["Billers:TopUpNet:SigningSecret"];
        var timestamp = Request.Headers["X-TopUpNet-Timestamp"].ToString();
        var signature = Request.Headers["X-TopUpNet-Signature"].ToString();
        if (string.IsNullOrWhiteSpace(secret) || timestamp.Length == 0 || signature.Length == 0)
        {
            return Problem(statusCode: 401, title: "Invalid callback authentication.");
        }

        using var body = new MemoryStream();
        await Request.Body.CopyToAsync(body, cancellationToken);
        var bytes = body.ToArray();
        var verifier = new TopUpNetCallbackVerifier(secret, clock);
        if (!verifier.Verify(timestamp, signature, bytes))
        {
            return Problem(statusCode: 401, title: "Invalid callback authentication.");
        }

        CallbackBody? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<CallbackBody>(bytes, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return Problem(statusCode: 400, title: "Invalid callback.");
        }

        if (parsed is null || !ValidReference(parsed.EventId) || !ValidReference(parsed.PaymentReference)
            || !ValidReference(parsed.ExternalReference) || parsed.Currency != "EGP" || parsed.Principal <= 0
            || decimal.Round(parsed.Principal, 2) != parsed.Principal || parsed.Outcome is not ("success" or "failed"))
        {
            return Problem(statusCode: 400, title: "Invalid callback.");
        }

        var evidence = new BillerCallbackEvidence("topupnet", parsed.EventId, parsed.PaymentReference,
            parsed.ExternalReference, parsed.Principal, parsed.Currency, parsed.Outcome == "success");
        var receipt = await inbox.RecordAsync(evidence, cancellationToken);
        if (receipt == BillerCallbackReceipt.Received)
        {
            var decision = await settlementBridge.ApplyCallbackAsync(
                new IncomingCallbackEvidence(
                    evidence.BillerCode,
                    evidence.EventId,
                    evidence.PaymentReference,
                    evidence.ExternalReference,
                    evidence.Principal,
                    evidence.Currency,
                    evidence.Succeeded),
                cancellationToken);
            if (decision != PaymentEvidenceDecision.Applied)
            {
                logger.LogInformation(
                    "TopUpNet callback {EventId} for payment {PaymentReference} resulted in {Decision}.",
                    evidence.EventId,
                    evidence.PaymentReference,
                    decision);
            }
        }
        else
        {
            logger.LogInformation("TopUpNet callback recorded as {Receipt}.", receipt);
        }

        return Ok();
    }

    private static bool ValidReference(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(character => char.IsAsciiLetterOrDigit(character)
            || character is '-' or '_' or '.');

    private sealed record CallbackBody(string EventId, string PaymentReference, string ExternalReference,
        decimal Principal, string Currency, string Outcome);
}
