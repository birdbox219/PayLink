using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface ILedgerJournalService
{
    Task<JournalAppendOutcome> PostBalancedJournalAsync(
        PostJournalCommand command,
        CancellationToken cancellationToken);

    Task<PostedJournalView?> GetJournalAsync(
        string eventReference,
        CancellationToken cancellationToken);

    Task<ReconstructedAccountLedger?> ReconstructWalletLedgerAsync(
        Guid walletId,
        CancellationToken cancellationToken);
}

public sealed record PostJournalCommand(
    string EventReference,
    string Kind,
    IReadOnlyList<LedgerPostingLine> Lines,
    Guid? PaymentId = null,
    Guid? ReversesId = null,
    JournalAuditRecord? Audit = null);

/// <summary>
/// Coordinates balanced double-entry journal posting and balance reconstruction from committed entries.
/// </summary>
public sealed class LedgerJournalService(ILedgerJournalStore store, TimeProvider clock) : ILedgerJournalService
{
    public Task<JournalAppendOutcome> PostBalancedJournalAsync(
        PostJournalCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var journal = new LedgerJournal(
            id: Guid.NewGuid(),
            eventReference: command.EventReference,
            kind: command.Kind,
            currency: CurrencyCodes.Egp,
            postedAtUtc: clock.GetUtcNow(),
            lines: command.Lines,
            paymentId: command.PaymentId,
            reversesId: command.ReversesId);

        return store.AppendAtomicAsync(journal, command.Audit, cancellationToken);
    }

    public Task<PostedJournalView?> GetJournalAsync(
        string eventReference,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventReference);
        return store.GetByEventReferenceAsync(eventReference.Trim(), cancellationToken);
    }

    public Task<ReconstructedAccountLedger?> ReconstructWalletLedgerAsync(
        Guid walletId,
        CancellationToken cancellationToken)
    {
        if (walletId == Guid.Empty)
        {
            throw new ArgumentException("Wallet id cannot be empty.", nameof(walletId));
        }

        return store.ReconstructWalletLedgerAsync(walletId, cancellationToken);
    }
}
