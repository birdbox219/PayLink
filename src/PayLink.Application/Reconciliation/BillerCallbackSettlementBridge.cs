namespace PayLink.Application.Reconciliation;

/// <summary>
/// Normalized callback input matching BillerIntegration's BillerCallbackEvidence shape so webhook
/// inbox items route through PaymentEvidenceProcessor without coupling to Infrastructure.
/// </summary>
public sealed record IncomingCallbackEvidence(
    string BillerCode,
    string EventId,
    string PaymentReference,
    string ExternalReference,
    decimal Principal,
    string Currency,
    bool Succeeded);

/// <summary>Routes durable biller callback inbox evidence through Payment Processing.</summary>
public sealed class BillerCallbackSettlementBridge(PaymentEvidenceProcessor processor)
{
    public Task<PaymentEvidenceDecision> ApplyCallbackAsync(
        IncomingCallbackEvidence callback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentException.ThrowIfNullOrWhiteSpace(callback.EventId);

        var evidence = new SettlementEvidence(
            callback.BillerCode,
            $"webhook:{callback.EventId}",
            1,
            callback.PaymentReference,
            callback.ExternalReference,
            callback.Principal,
            callback.Currency,
            callback.Succeeded ? SettlementOutcome.Paid : SettlementOutcome.Refused);

        return processor.ProcessAsync(evidence, cancellationToken);
    }
}
