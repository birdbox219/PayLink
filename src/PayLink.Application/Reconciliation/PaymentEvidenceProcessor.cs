namespace PayLink.Application.Reconciliation;

public enum PaymentSettlementState
{
    Initiated,
    FundsHeld,
    SentToBiller,
    Unknown,
    Completed,
    Rejected,
    Failed,
    Refunded
}

public enum SettlementOutcome { Paid, Refused }
public enum PaymentEvidenceDecision { Applied, Duplicate, DiscrepancyOpened, PaymentNotFound }

public sealed record PaymentForSettlement(
    string PaymentReference,
    string BillerCode,
    decimal Principal,
    string Currency,
    PaymentSettlementState State,
    string? ExternalReference,
    long Version = 0,
    string? StateEvidenceReference = null,
    string? StateEvidenceSummary = null);

public sealed record SettlementEvidence(
    string BillerCode,
    string FileId,
    int RowNumber,
    string PaymentReference,
    string? ExternalReference,
    decimal Principal,
    string Currency,
    SettlementOutcome Outcome,
    bool IsDefinitiveAbsence = false);

public sealed record SettlementDiscrepancy(
    string ConflictKey,
    string ConflictType,
    string BillerCode,
    string FileId,
    int RowNumber,
    string PaymentReference,
    string SourceReference,
    string Reason,
    PaymentForSettlement? LocalPayment,
    SettlementEvidence Evidence);

/// <summary>
/// Persistence boundary owned by Payment Processing. Implementations must reread/lock and compare
/// the expected payment version, apply state, journal, audit, evidence and outbox atomically, and
/// enforce unique business-effect and evidence keys. A false apply result means a competing event won.
/// Discrepancy writes must be unique by ConflictKey and append each source/evidence reference to that case.
/// </summary>
public interface IPaymentSettlementStore
{
    Task<PaymentForSettlement?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default);
    Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default);
    Task<bool> ApplyCaptureAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default);
    Task<bool> ApplyFailureAndReleaseAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default);
    Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default);
    Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default);
}

/// <summary>Routes all settlement outcomes through Payment Processing; it never posts ledger lines itself.</summary>
public sealed class PaymentEvidenceProcessor(IPaymentSettlementStore store)
{
    public async Task<PaymentEvidenceDecision> ProcessAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.IsDefinitiveAbsence && evidence.Outcome != SettlementOutcome.Refused)
            throw new ArgumentException("Definitive absence can only establish non-receipt.", nameof(evidence));
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (await store.HasEvidenceAsync(evidence, cancellationToken))
                return PaymentEvidenceDecision.Duplicate;

            var payment = await store.FindPaymentAsync(evidence.PaymentReference, cancellationToken);
            if (payment is null)
            {
                await OpenDiscrepancy(evidence, "missing-local", "Settlement row has no matching local payment.", null, cancellationToken);
                return PaymentEvidenceDecision.PaymentNotFound;
            }

            var mismatch = GetMismatch(payment, evidence);
            if (mismatch is not null)
            {
                await OpenDiscrepancy(evidence, mismatch.Value.Type, mismatch.Value.Message, payment, cancellationToken);
                return PaymentEvidenceDecision.DiscrepancyOpened;
            }

            if (payment.State is PaymentSettlementState.Completed or PaymentSettlementState.Rejected or PaymentSettlementState.Refunded)
            {
                var sameOutcome = (payment.State == PaymentSettlementState.Completed && evidence.Outcome == SettlementOutcome.Paid)
                    || (payment.State == PaymentSettlementState.Refunded && evidence.Outcome == SettlementOutcome.Refused);
                if (sameOutcome)
                {
                    await store.RecordEvidenceAsync(evidence, cancellationToken);
                    return PaymentEvidenceDecision.Duplicate;
                }

                await OpenDiscrepancy(evidence, "terminal-outcome", $"Conflicting settlement outcome for terminal payment state {payment.State}.", payment, cancellationToken);
                return PaymentEvidenceDecision.DiscrepancyOpened;
            }

            if (payment.State is not (PaymentSettlementState.SentToBiller or PaymentSettlementState.Unknown))
            {
                await OpenDiscrepancy(evidence, "state-not-applicable", $"Settlement evidence is not applicable while payment is {payment.State}.", payment, cancellationToken);
                return PaymentEvidenceDecision.DiscrepancyOpened;
            }

            var applied = evidence.Outcome == SettlementOutcome.Paid
                ? await store.ApplyCaptureAsync(payment, evidence, cancellationToken)
                : await store.ApplyFailureAndReleaseAsync(payment, evidence, cancellationToken);
            if (applied) return PaymentEvidenceDecision.Applied;
            // A callback or another reconciliation worker changed the version. Re-read and classify the winner.
        }
        throw new InvalidOperationException("Payment evidence kept changing during settlement; retry the reconciliation row.");
    }

    private static (string Type, string Message)? GetMismatch(PaymentForSettlement payment, SettlementEvidence evidence)
    {
        if (!string.Equals(payment.BillerCode, evidence.BillerCode, StringComparison.OrdinalIgnoreCase)) return ("biller-mismatch", "Biller code does not match payment.");
        if (payment.Principal != evidence.Principal) return ("principal-mismatch", "Principal does not match payment.");
        if (!string.Equals(payment.Currency, evidence.Currency, StringComparison.OrdinalIgnoreCase)) return ("currency-mismatch", "Currency does not match payment.");
        if (!evidence.IsDefinitiveAbsence && payment.ExternalReference is not null && evidence.ExternalReference is not null
            && !string.Equals(payment.ExternalReference, evidence.ExternalReference, StringComparison.Ordinal)) return ("external-reference-mismatch", "External reference does not match payment.");
        return null;
    }

    private Task OpenDiscrepancy(SettlementEvidence evidence, string conflictType, string reason, PaymentForSettlement? localPayment, CancellationToken cancellationToken)
    {
        var source = evidence.IsDefinitiveAbsence
            ? $"{evidence.FileId}:absence:{evidence.PaymentReference}"
            : $"{evidence.FileId}:{evidence.RowNumber}";
        var key = $"{evidence.BillerCode}:{evidence.PaymentReference}:{conflictType}";
        return store.RecordDiscrepancyAsync(new SettlementDiscrepancy(
            key, conflictType, evidence.BillerCode, evidence.FileId, evidence.RowNumber, evidence.PaymentReference, source, reason, localPayment, evidence), cancellationToken);
    }
}
