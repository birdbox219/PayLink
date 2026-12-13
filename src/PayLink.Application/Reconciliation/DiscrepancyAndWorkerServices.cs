using PayLink.Application.Payments;

namespace PayLink.Application.Reconciliation;

public enum DiscrepancyResolutionDisposition
{
    Open,
    ConfirmedExternalMismatch,
    ResolvedByManualEvidence,
    CompensatingRefundAuthorized
}

public sealed record DiscrepancyCase(
    string ConflictKey,
    string ConflictType,
    string BillerCode,
    string PaymentReference,
    string Reason,
    DiscrepancyResolutionDisposition Status,
    IReadOnlyList<string> EvidenceSources,
    string? AssigneeActorId,
    string? ResolutionReason,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset? ResolvedAtUtc);

public interface IDiscrepancyCaseStore
{
    Task<IReadOnlyList<DiscrepancyCase>> ListAsync(DiscrepancyResolutionDisposition? status = null, CancellationToken cancellationToken = default);
    Task<DiscrepancyCase?> FindAsync(string conflictKey, CancellationToken cancellationToken = default);
    Task SaveAsync(DiscrepancyCase discrepancy, CancellationToken cancellationToken = default);
}

/// <summary>
/// Support and finance investigation of conflicting evidence (US-37).
/// Resolving a discrepancy records evidence and reason; it never edits balances or terminal payment state.
/// </summary>
public sealed class DiscrepancyResolutionService(IDiscrepancyCaseStore store, TimeProvider clock)
{
    public Task<IReadOnlyList<DiscrepancyCase>> ListAsync(
        DiscrepancyResolutionDisposition? status = null,
        CancellationToken cancellationToken = default)
        => store.ListAsync(status, cancellationToken);

    public async Task<DiscrepancyCase> ResolveAsync(
        string conflictKey,
        string actorId,
        DiscrepancyResolutionDisposition disposition,
        string resolutionReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conflictKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolutionReason);
        if (disposition == DiscrepancyResolutionDisposition.Open)
            throw new ArgumentException("Resolution requires a non-open disposition.", nameof(disposition));

        var existing = await store.FindAsync(conflictKey.Trim(), cancellationToken)
            ?? throw new InvalidOperationException($"Discrepancy '{conflictKey}' was not found.");

        if (existing.Status != DiscrepancyResolutionDisposition.Open)
            throw new InvalidOperationException($"Discrepancy '{conflictKey}' is already resolved.");

        var updated = existing with
        {
            Status = disposition,
            AssigneeActorId = actorId.Trim(),
            ResolutionReason = resolutionReason.Trim(),
            ResolvedAtUtc = clock.GetUtcNow()
        };

        await store.SaveAsync(updated, cancellationToken);
        return updated;
    }
}

public sealed record SettlementFileReadyEvent(
    string EventId,
    ReadOnlyMemory<byte> FileContent,
    SettlementManifest Manifest,
    bool SourceAuthenticated);

public interface IReconciliationConsumerInbox
{
    Task<bool> TryBeginEventAsync(string consumerName, string eventId, CancellationToken cancellationToken = default);
    Task MarkCompletedAsync(string consumerName, string eventId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Broker-backed Reconciliation worker handler: deduplicates redelivered events in an inbox
/// and delegates to the exact same monolith SettlementFileReconciliationService -> PaymentEvidenceProcessor path.
/// </summary>
public sealed class ReconciliationWorkerConsumer(
    IReconciliationConsumerInbox inbox,
    SettlementFileReconciliationService reconciliationService)
{
    public const string ConsumerName = "reconciliation-worker";

    public async Task<SettlementRunSummary?> HandleAsync(
        SettlementFileReadyEvent message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.EventId);

        if (!await inbox.TryBeginEventAsync(ConsumerName, message.EventId, cancellationToken))
            return null; // Already processed by this consumer; safe idempotent redelivery.

        var summary = await reconciliationService.ReconcileAsync(
            message.FileContent,
            message.Manifest,
            message.SourceAuthenticated,
            cancellationToken);

        await inbox.MarkCompletedAsync(ConsumerName, message.EventId, cancellationToken);
        return summary;
    }
}
