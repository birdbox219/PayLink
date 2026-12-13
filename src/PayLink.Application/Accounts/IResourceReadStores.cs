namespace PayLink.Application.Accounts;

public interface IWalletReadStore
{
    Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken);
    Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken);
    Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(Guid walletId, CancellationToken cancellationToken);
}

public interface IPaymentReadStore
{
    Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(Guid ownerId, CancellationToken cancellationToken);
    Task<PaymentSummaryView?> GetPaymentByReferenceAsync(string reference, CancellationToken cancellationToken);
}

public interface IAuditReadStore
{
    Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken);
}

public sealed record WalletSummary(
    Guid WalletId,
    Guid OwnerId,
    string Currency,
    decimal AvailableBalance,
    decimal HeldBalance,
    DateTimeOffset CreatedAt);

public sealed record LedgerEntryView(
    Guid JournalId,
    int LineNo,
    string EventReference,
    string JournalKind,
    string AccountBucket,
    decimal SignedAmount,
    string Currency,
    Guid? PaymentId,
    DateTimeOffset PostedAt);

public sealed record PaymentSummaryView(
    Guid PaymentId,
    string Reference,
    Guid OwnerId,
    Guid PayerId,
    Guid? AgentId,
    Guid FundingWalletId,
    string Channel,
    string State,
    DateOnly BusinessDate,
    decimal Principal,
    decimal Fee,
    decimal Total,
    decimal Commission,
    DateTimeOffset CreatedAt);

public sealed record AuditEventView(
    Guid Id,
    Guid? ActorUserId,
    string? ActorJob,
    string EntityType,
    string EntityRef,
    string Action,
    string? Reason,
    string? CorrelationId,
    string? MaskedBefore,
    string? MaskedAfter,
    DateTimeOffset AtUtc);
