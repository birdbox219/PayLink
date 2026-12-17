using System.Text.Json;
using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Payments;

public sealed record AuthorizePaymentCommand(
    string ActorId,
    PaymentChannel Channel,
    string IdempotencyKey,
    string QuoteId,
    decimal AuthorizedTotal,
    string Currency,
    string? BuyerPhone = null,
    string? CorrelationId = null);

/// <summary>
/// Authorizes customer and retail agent payments:
/// 1. Claims (actor, operation, key) before counting velocity or consuming a quote.
/// 2. Revalidates quote, fixed-invoice uniqueness, Fraud Chain of Responsibility and wallet funds under wallet lock.
/// 3. Commits hold, quote consumption, dispatch work, audit and original 202 response together.
/// </summary>
public sealed class PaymentAuthorizationService(
    IdempotentPaymentCreator idempotency,
    IPaymentAuthorizationUnitOfWork unitOfWork,
    IServiceCatalogReader catalog,
    IPricingRuleReader pricing,
    TimeProvider clock,
    IFraudCheckHandler? fraudChain = null)
{
    private readonly IFraudCheckHandler _fraudChain = fraudChain ?? DefaultFraudCheckChain.Create();

    public Task<PaymentCreationResponse> AuthorizeAsync(
        AuthorizePaymentCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.ActorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.IdempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.QuoteId);

        var operation = command.Channel == PaymentChannel.RetailAgent
            ? "create-agent-payment"
            : "create-payment";

        var fingerprint = CanonicalPaymentIntent.ComputeFingerprint(
            command.Channel,
            command.QuoteId,
            command.AuthorizedTotal,
            command.Currency,
            command.BuyerPhone);

        var normalizedBuyerPhone = command.Channel == PaymentChannel.RetailAgent
            ? EgyptianPhoneNormalizer.Normalize(command.BuyerPhone ?? string.Empty)
            : string.IsNullOrWhiteSpace(command.BuyerPhone) ? null : EgyptianPhoneNormalizer.Normalize(command.BuyerPhone);

        return idempotency.CreateAsync(
            command.ActorId,
            operation,
            command.IdempotencyKey,
            fingerprint,
            () => ExecuteAuthorizationAsync(command, normalizedBuyerPhone, cancellationToken),
            cancellationToken);
    }

    private Task<PaymentCreationResponse> ExecuteAuthorizationAsync(
        AuthorizePaymentCommand command,
        string? normalizedBuyerPhone,
        CancellationToken cancellationToken)
    {
        return unitOfWork.ExecuteInWalletTransactionAsync(command.ActorId, async tx =>
        {
            await tx.LockWalletAsync(command.ActorId, cancellationToken);
            var now = clock.GetUtcNow();
            var cairoDate = CairoBusinessDate.FromUtc(now);
            var correlationId = string.IsNullOrWhiteSpace(command.CorrelationId)
                ? Guid.NewGuid().ToString("N")
                : command.CorrelationId.Trim();

            var quote = await tx.FindQuoteForUpdateAsync(command.QuoteId, cancellationToken);
            if (quote is null)
            {
                return ErrorResponse(404, "quote_not_found", "Quote was not found.");
            }

            var offer = await catalog.FindServiceAsync(quote.BillerCode, quote.ServiceCode, cancellationToken);
            var serviceActive = offer is not null && offer.BillerActive && offer.ServiceActive;

            try
            {
                quote.ValidateForAuthorization(
                    command.ActorId,
                    command.Channel,
                    command.AuthorizedTotal,
                    command.Currency,
                    serviceActive,
                    now);
            }
            catch (QuoteValidationException ex)
            {
                var status = ex.ErrorCode switch
                {
                    QuoteValidationErrorCode.OwnershipMismatch => 403,
                    QuoteValidationErrorCode.ServiceDisabled => 422,
                    _ => 409
                };
                return ErrorResponse(status, ex.ErrorCode.ToString(), ex.Message);
            }

            var current = await pricing.CalculateAsync(quote.BillerCode, quote.ServiceCode, quote.Principal,
                command.Channel, now, cancellationToken);
            if (current.Fee != quote.Fee || current.Commission != quote.Commission)
                return ErrorResponse(409, "price_changed", "Request a fresh quote and authorize the new price.");

            var wallet = await tx.ReadSnapshotAsync(cairoDate, now, current.Limits.WindowSeconds, cancellationToken);

            if (command.Channel == PaymentChannel.RetailAgent && (!wallet.IsAgent || wallet.KycTier != KycTier.Verified))
                return ErrorResponse(403, "verified_agent_required", "Only a verified agent can fund a walk-in sale.");

            if (quote.InvoiceId is not null && quote.BillingPeriod is not null)
            {
                var alreadyPaidOrActive = await tx.HasActiveOrCompletedFixedInvoiceAsync(
                    quote.BillerCode,
                    quote.InvoiceId,
                    quote.BillingPeriod,
                    cancellationToken);
                if (alreadyPaidOrActive)
                {
                    return ErrorResponse(409, "duplicate_fixed_invoice", "This fixed bill already has an active or completed payment.");
                }
            }

            var paymentRef = $"PL-{Guid.NewGuid():N}"[..15].ToUpperInvariant();
            var payment = Payment.Initiate(
                paymentRef,
                command.Channel,
                command.ActorId,
                wallet.WalletId,
                quote.BillerCode,
                quote.ServiceCode,
                quote.AccountReference,
                quote.InvoiceId,
                quote.BillingPeriod,
                quote.QuoteId,
                normalizedBuyerPhone,
                quote.Principal,
                quote.Fee,
                quote.Currency,
                quote.PricingVersion,
                current.RuleVersion,
                now);

            var riskResult = _fraudChain.Handle(new FraudCheckContext(
                command.ActorId,
                wallet.WalletId,
                wallet.KycTier,
                command.Channel == PaymentChannel.RetailAgent,
                quote.Principal,
                quote.Fee,
                quote.Total,
                quote.Currency,
                offer!.MinPrincipal,
                offer.MaxPrincipal,
                wallet.ActiveRestrictions,
                wallet.RecentDistinctAttemptCount,
                wallet.DailyExposureUsed,
                now, current.Limits));

            if (!riskResult.IsAllowed)
            {
                var reason = riskResult.Reason ?? "Payment declined by risk checks.";
                payment.Reject(reason, $"RISK-{paymentRef}", now);
                DateTimeOffset? blockExpiry = riskResult.ShouldTriggerVelocityBlock
                    ? now + riskResult.RetryAfter!.Value
                    : null;

                await tx.RecordRejectionAttemptAsync(new PaymentRejectionRecord(
                    payment,
                    command.ActorId,
                    wallet.WalletId,
                    reason,
                    riskResult.RejectionCode.ToString(),
                    riskResult.ShouldTriggerVelocityBlock,
                    blockExpiry,
                    now,
                    correlationId), cancellationToken);

                var status = riskResult.RejectionCode == FraudRejectionCode.VelocityLimitExceeded ? 429 : 422;
                return RejectedPaymentResponse(status, paymentRef, riskResult.RejectionCode.ToString(), reason, riskResult.RetryAfter);
            }

            if (wallet.AvailableBalance < quote.Total)
            {
                const string reason = "Insufficient available wallet balance for principal plus fee.";
                payment.Reject(reason, $"FUNDS-{paymentRef}", now);
                await tx.RecordRejectionAttemptAsync(new PaymentRejectionRecord(
                    payment,
                    command.ActorId,
                    wallet.WalletId,
                    reason,
                    "InsufficientFunds",
                    TriggerVelocityBlock: false,
                    VelocityBlockExpiresAtUtc: null,
                    now,
                    correlationId), cancellationToken);

                return RejectedPaymentResponse(422, paymentRef, "InsufficientFunds", reason);
            }

            var holdRef = $"HOLD-{paymentRef}";
            quote.Consume(now);
            payment.HoldFunds(holdRef, now);

            var body = JsonSerializer.Serialize(new
            {
                reference = paymentRef,
                state = payment.StateKind.ToString(),
                statusUrl = $"/api/payments/{paymentRef}"
            });
            var response = new PaymentCreationResponse(202, paymentRef, $"/api/payments/{paymentRef}", body);

            await tx.CommitAuthorizationAsync(
                new PaymentAuthorizationCommit(payment, quote, holdRef, now, response, correlationId),
                cancellationToken);

            return response;
        }, cancellationToken);
    }

    private static PaymentCreationResponse ErrorResponse(int statusCode, string code, string message)
        => new(statusCode, string.Empty, string.Empty, JsonSerializer.Serialize(new { code, message }));

    private static PaymentCreationResponse RejectedPaymentResponse(int statusCode, string paymentRef, string code, string message, TimeSpan? retryAfter = null)
        => new(statusCode, paymentRef, $"/api/payments/{paymentRef}", JsonSerializer.Serialize(new { reference = paymentRef, state = "Rejected", code, message, retryAfterSeconds = retryAfter.HasValue ? (int?)Math.Ceiling(retryAfter.Value.TotalSeconds) : null }));
}
