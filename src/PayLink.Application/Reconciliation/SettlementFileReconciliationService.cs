namespace PayLink.Application.Reconciliation;

public enum SettlementRunDisposition { Started, Resumed, AlreadyCompleted, FileIdentityConflict }

public sealed record SettlementRunSummary(
    string RunId,
    string BillerCode,
    string FileId,
    string Sha256Digest,
    int PhysicalRowCount,
    int UniquePaymentCount,
    int AppliedCount,
    int DuplicateCount,
    int DiscrepancyCount,
    int MissingLocalPaymentCount,
    int DefinitiveAbsenceCount);

public sealed record SettlementRunStart(SettlementRunDisposition Disposition, string RunId, SettlementRunSummary? CompletedSummary = null);

/// <summary>
/// Atomically reserves (biller,file ID) and persists the digest. Same ID+digest resumes or replays;
/// same ID with different bytes is quarantined. Implement this in Infrastructure with durable storage.
/// </summary>
public interface ISettlementRunStore
{
    Task<SettlementRunStart> BeginAsync(string billerCode, string fileId, string sha256Digest, CancellationToken cancellationToken = default);
    Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default);
}

/// <summary>Queries only dispatches whose biller, reference and dispatch time lie within validated coverage.</summary>
public interface IPaymentAbsenceQuery
{
    Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(
        string billerCode,
        DateTimeOffset coveredFrom,
        DateTimeOffset coveredUntil,
        IReadOnlySet<string> includedPaymentReferences,
        CancellationToken cancellationToken = default);
}

public interface INetCoBatchGuard
{
    Task ValidateAsync(ValidatedSettlementFile file, CancellationToken ct);
}

public sealed class SettlementFileIdentityConflictException(string message) : Exception(message);

/// <summary>Validates a whole file before matching unique rows and routing each decision through Payment Processing.</summary>
public sealed class SettlementFileReconciliationService(
    SettlementFileValidator validator,
    PaymentEvidenceProcessor paymentProcessing,
    ISettlementRunStore runStore,
    IPaymentAbsenceQuery absenceQuery,
    bool billerAbsenceIsDefinitive = false, INetCoBatchGuard? netCo = null)
{
    public async Task<SettlementRunSummary> ReconcileAsync(
        ReadOnlyMemory<byte> content,
        SettlementManifest manifest,
        bool sourceAuthenticated,
        CancellationToken cancellationToken = default)
    {
        var file = validator.Validate(content.Span, manifest, sourceAuthenticated);
        if (manifest.BillerCode.Equals("netco", StringComparison.OrdinalIgnoreCase))
            await (netCo ?? throw new SettlementFileValidationException("NetCo batch store required.")).ValidateAsync(file, cancellationToken);
        var start = await runStore.BeginAsync(manifest.BillerCode, manifest.FileId, file.Sha256Digest, cancellationToken);
        if (start.Disposition == SettlementRunDisposition.FileIdentityConflict)
            throw new SettlementFileIdentityConflictException("File ID was previously used with different content; the new file is quarantined.");
        if (start.Disposition == SettlementRunDisposition.AlreadyCompleted)
            return start.CompletedSummary ?? throw new InvalidOperationException("A completed settlement run must include its saved summary.");

        var applied = 0;
        var duplicates = 0;
        var discrepancies = 0;
        var missing = 0;
        var definitiveAbsences = 0;
        var includedReferences = new HashSet<string>(file.Rows.Select(row => row.PaymentReference), StringComparer.Ordinal);
        foreach (var row in file.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evidence = new SettlementEvidence(
                manifest.BillerCode, manifest.FileId, row.SourceRowNumber, row.PaymentReference,
                row.ExternalReference, row.Principal, row.Currency, row.Outcome);
            var decision = await paymentProcessing.ProcessAsync(evidence, cancellationToken);
            switch (decision)
            {
                case PaymentEvidenceDecision.Applied: applied++; break;
                case PaymentEvidenceDecision.Duplicate: duplicates++; break;
                case PaymentEvidenceDecision.DiscrepancyOpened: discrepancies++; break;
                case PaymentEvidenceDecision.PaymentNotFound: discrepancies++; missing++; break;
                default: throw new ArgumentOutOfRangeException(nameof(decision));
            }
        }

        if (manifest.IsComplete && billerAbsenceIsDefinitive)
        {
            var omitted = await absenceQuery.FindOmittedPaymentsAsync(
                manifest.BillerCode, manifest.CoveredFrom, manifest.CoveredUntil, includedReferences, cancellationToken);
            foreach (var payment in omitted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var absence = new SettlementEvidence(manifest.BillerCode, manifest.FileId, 0,
                    payment.PaymentReference, payment.ExternalReference, payment.Principal, payment.Currency,
                    SettlementOutcome.Refused, IsDefinitiveAbsence: true);
                var decision = await paymentProcessing.ProcessAsync(absence, cancellationToken);
                if (decision == PaymentEvidenceDecision.Applied) definitiveAbsences++;
                else if (decision == PaymentEvidenceDecision.DiscrepancyOpened) discrepancies++;
                else if (decision == PaymentEvidenceDecision.PaymentNotFound) { discrepancies++; missing++; }
                else duplicates++;
            }
        }

        var summary = new SettlementRunSummary(start.RunId, manifest.BillerCode, manifest.FileId, file.Sha256Digest,
            file.PhysicalRowCount, file.Rows.Count, applied, duplicates, discrepancies, missing, definitiveAbsences);
        await runStore.CompleteAsync(summary, cancellationToken);
        return summary;
    }
}
