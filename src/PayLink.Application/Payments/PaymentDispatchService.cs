using PayLink.Domain.Payments;

namespace PayLink.Application.Payments;

/// <summary>
/// Dispatches held payments outside wallet locks (sending principal only), schedules +1/+5/+15 min
/// status checks for Unknown outcomes, and never releases funds on timeout or check exhaustion.
/// </summary>
public sealed class PaymentDispatchService(
    IPaymentDispatchStore store,
    IBillerGatewayPort billerGateway,
    TimeProvider clock)
{
    public static readonly TimeSpan[] StatusCheckOffsets =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15)
    ];

    public async Task<PaymentStateKind> DispatchAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);

        var payment = await store.FindForDispatchAsync(paymentReference, cancellationToken)
            ?? throw new InvalidOperationException($"Payment {paymentReference} was not found for dispatch.");

        if (payment.StateKind != PaymentStateKind.FundsHeld)
            return payment.StateKind;

        var now = clock.GetUtcNow();
        var dispatchRef = $"DISP-{payment.Reference}";
        payment.MarkSentToBiller(dispatchRef, now);

        if (!await store.TryMarkSentToBillerAsync(payment, dispatchRef, now, cancellationToken))
        {
            var reloaded = await store.FindForDispatchAsync(paymentReference, cancellationToken);
            return reloaded?.StateKind ?? PaymentStateKind.FundsHeld;
        }

        BillerDispatchOutcome outcome;
        try
        {
            outcome = await billerGateway.PayAsync(
                new BillerPayInstruction(
                    payment.Reference,
                    payment.BillerCode,
                    payment.AccountReference,
                    payment.InvoiceId,
                    payment.BillingPeriod,
                    payment.Principal,
                    payment.Currency),
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            outcome = BillerDispatchOutcome.Unknown with { Reason = "Live biller request timed out; funds remain held." };
        }
        catch (HttpRequestException ex)
        {
            outcome = BillerDispatchOutcome.Unknown with { Reason = $"Biller transport error: {ex.Message}" };
        }

        return await ApplyDispatchOutcomeAsync(payment, outcome, "DISPATCH", cancellationToken);
    }

    public async Task<PaymentStateKind> RunStatusCheckAsync(
        string paymentReference,
        int attemptNumber,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);

        var payment = await store.FindForDispatchAsync(paymentReference, cancellationToken);
        if (payment is null)
            return PaymentStateKind.Unknown;

        if (payment.IsTerminal)
        {
            await store.CompleteStatusCheckAttemptAsync(paymentReference, attemptNumber, cancelRemaining: true, cancellationToken);
            return payment.StateKind;
        }

        if (payment.StateKind != PaymentStateKind.Unknown)
        {
            await store.CompleteStatusCheckAttemptAsync(paymentReference, attemptNumber, cancelRemaining: false, cancellationToken);
            return payment.StateKind;
        }

        BillerDispatchOutcome status;
        try
        {
            // Read-only status query by stable reference; never creates a second payment.
            status = await billerGateway.GetStatusAsync(payment.BillerCode, payment.Reference, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            status = BillerDispatchOutcome.Unknown with { Reason = "Status inquiry inconclusive; funds remain held." };
        }

        var now = clock.GetUtcNow();
        var evidenceRef = $"STATUS-{payment.Reference}-{attemptNumber}";

        bool persisted;
        switch (status.Kind)
        {
            case BillerDispatchOutcomeKind.Confirmed:
                payment.Complete(status.ExternalReference, evidenceRef, commission: payment.Channel == PaymentChannel.RetailAgent ? decimal.Round(payment.Fee * 0.40m, 2, MidpointRounding.AwayFromZero) : 0.00m, now);
                persisted = await store.TryApplyCompletionAsync(payment, status.ExternalReference, evidenceRef, now, cancellationToken);
                break;

            case BillerDispatchOutcomeKind.Refused:
                var refusalReason = status.Reason ?? "Biller status confirmed definitive refusal.";
                payment.FailAndRelease(refusalReason, evidenceRef, $"REL-{payment.Reference}", now);
                persisted = await store.TryApplyRefusalAndReleaseAsync(payment, refusalReason, evidenceRef, $"REL-{payment.Reference}", now, cancellationToken);
                break;

            default:
                // Exhausting all 3 status checks is NEVER a refusal; payment stays Unknown with funds held.
                await store.CompleteStatusCheckAttemptAsync(paymentReference, attemptNumber, cancelRemaining: false, cancellationToken);
                return payment.StateKind;
        }

        // A rejected write leaves the current and remaining checks retryable unless another writer settled it.
        var durableState = persisted
            ? payment.StateKind
            : await ReadPersistedStateAsync(paymentReference, PaymentStateKind.Unknown, cancellationToken);
        if (durableState is PaymentStateKind.Completed or PaymentStateKind.Refunded or PaymentStateKind.Rejected)
        {
            await store.CompleteStatusCheckAttemptAsync(paymentReference, attemptNumber, cancelRemaining: true, cancellationToken);
        }

        return durableState;
    }

    public async Task<PaymentStateKind> HandlePendingDeadlineExpiredAsync(
        string paymentReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);

        var payment = await store.FindForDispatchAsync(paymentReference, cancellationToken);
        if (payment is null || payment.StateKind != PaymentStateKind.SentToBiller)
            return payment?.StateKind ?? PaymentStateKind.Unknown;

        var now = clock.GetUtcNow();
        const string reason = "Expected asynchronous callback did not arrive before deadline.";
        var evidenceRef = $"TIMEOUT-{payment.Reference}";
        payment.MarkUnknown(reason, evidenceRef, now);

        var checks = BuildStatusSchedule(payment, now);
        return await store.TryMarkUnknownAndScheduleChecksAsync(payment, reason, evidenceRef, checks, now, cancellationToken)
            ? payment.StateKind
            : await ReadPersistedStateAsync(paymentReference, PaymentStateKind.SentToBiller, cancellationToken);
    }

    private async Task<PaymentStateKind> ApplyDispatchOutcomeAsync(
        Payment payment,
        BillerDispatchOutcome outcome,
        string sourcePrefix,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var evidenceRef = $"{sourcePrefix}-{payment.Reference}";

        switch (outcome.Kind)
        {
            case BillerDispatchOutcomeKind.Confirmed:
                var commission = payment.Channel == PaymentChannel.RetailAgent
                    ? decimal.Round(payment.Fee * 0.40m, 2, MidpointRounding.AwayFromZero)
                    : 0.00m;
                payment.Complete(outcome.ExternalReference, evidenceRef, commission, now);
                return await store.TryApplyCompletionAsync(payment, outcome.ExternalReference, evidenceRef, now, cancellationToken)
                    ? payment.StateKind
                    : await ReadPersistedStateAsync(payment.Reference, PaymentStateKind.SentToBiller, cancellationToken);

            case BillerDispatchOutcomeKind.Refused:
                var reason = outcome.Reason ?? "Biller refused the payment.";
                var releaseRef = $"REL-{payment.Reference}";
                payment.FailAndRelease(reason, evidenceRef, releaseRef, now);
                return await store.TryApplyRefusalAndReleaseAsync(payment, reason, evidenceRef, releaseRef, now, cancellationToken)
                    ? payment.StateKind
                    : await ReadPersistedStateAsync(payment.Reference, PaymentStateKind.SentToBiller, cancellationToken);

            case BillerDispatchOutcomeKind.Pending:
                // Accepted asynchronously (e.g., TopUpNet); keep SentToBiller and await signed callback.
                return payment.StateKind;

            default:
                var unknownReason = outcome.Reason ?? "Live biller outcome was ambiguous or timed out; funds remain held.";
                payment.MarkUnknown(unknownReason, evidenceRef, now);
                var checks = BuildStatusSchedule(payment, payment.FirstUncertainAtUtc ?? now);
                return await store.TryMarkUnknownAndScheduleChecksAsync(payment, unknownReason, evidenceRef, checks, now, cancellationToken)
                    ? payment.StateKind
                    : await ReadPersistedStateAsync(payment.Reference, PaymentStateKind.SentToBiller, cancellationToken);
        }
    }

    private async Task<PaymentStateKind> ReadPersistedStateAsync(
        string paymentReference, PaymentStateKind fallback, CancellationToken cancellationToken)
        => (await store.FindForDispatchAsync(paymentReference, cancellationToken))?.StateKind ?? fallback;

    private static IReadOnlyList<ScheduledStatusCheck> BuildStatusSchedule(Payment payment, DateTimeOffset firstUncertainUtc)
        => StatusCheckOffsets
            .Select((offset, idx) => new ScheduledStatusCheck(payment.Reference, payment.BillerCode, idx + 1, firstUncertainUtc + offset))
            .ToArray();
}
