using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Persistence port for posting atomic, balanced, append-only accounting journals
/// and reconstructing balances from committed ledger entries.
/// </summary>
public interface ILedgerJournalStore
{
    Task<JournalAppendOutcome> AppendAtomicAsync(
        LedgerJournal journal,
        JournalAuditRecord? audit,
        CancellationToken cancellationToken);

    Task<PostedJournalView?> GetByEventReferenceAsync(
        string eventReference,
        CancellationToken cancellationToken);

    Task<ReconstructedAccountLedger?> ReconstructWalletLedgerAsync(
        Guid walletId,
        CancellationToken cancellationToken);
}

public sealed record JournalAuditRecord(
    Guid AuditId,
    Guid? ActorUserId,
    string? ActorJob,
    string Action,
    string? Reason,
    string? CorrelationId);

public enum JournalAppendStatus
{
    Committed,
    DuplicateEventReference,
    WalletNotFound,
    NegativeBucketBalance
}

public sealed record JournalAppendOutcome(
    JournalAppendStatus Status,
    Guid? JournalId = null,
    string? ErrorMessage = null);

public sealed record PostedJournalLineView(
    int LineNo,
    Guid PostingAccountId,
    string AccountCode,
    string AccountKind,
    Guid? WalletId,
    decimal SignedAmount,
    string Currency);

public sealed record PostedJournalView(
    Guid JournalId,
    string EventReference,
    string Kind,
    Guid? PaymentId,
    Guid? ReversesId,
    string Currency,
    DateTimeOffset PostedAtUtc,
    IReadOnlyList<PostedJournalLineView> Lines)
{
    public decimal NetSum => Lines.Sum(line => line.SignedAmount);
}

public sealed record ReconstructedAccountLedger(
    Guid WalletId,
    string Currency,
    decimal AvailableBalance,
    decimal HeldBalance,
    IReadOnlyList<LedgerEntryView> Entries);
