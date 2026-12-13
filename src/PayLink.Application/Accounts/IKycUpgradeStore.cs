using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Persistence port for customer KYC upgrade requests, user tier promotion, and decision audit records.
/// </summary>
public interface IKycUpgradeStore
{
    Task<CustomerKycState?> GetCustomerKycStateAsync(Guid userId, CancellationToken cancellationToken);
    Task<KycRequestCreationOutcome> CreateRequestAsync(KycUpgradeRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken);
    Task<KycRequestDecisionTarget?> FindRequestByIdAsync(Guid requestId, CancellationToken cancellationToken);

    Task<KycDecisionSaveOutcome> SaveDecisionAsync(
        KycUpgradeRequest request,
        KycTier resultingTier,
        KycAuditEntry audit,
        CancellationToken cancellationToken);
}

public sealed record CustomerKycState(
    Guid UserId,
    KycTier KycTier,
    AccountStatus AccountStatus,
    KycUpgradeRequest? LatestRequest);

public sealed record PendingKycRequestItem(
    Guid Id,
    Guid SubjectUserId,
    string SubjectName,
    KycTier CurrentKycTier,
    string EvidenceReference,
    KycDecisionStatus Decision,
    DateTimeOffset CreatedAt);

public sealed record KycRequestDecisionTarget(
    KycUpgradeRequest Request,
    KycTier SubjectCurrentTier);

public sealed record KycAuditEntry(
    Guid AuditId,
    Guid ActorUserId,
    string EntityType,
    string EntityRef,
    string Action,
    string? Reason,
    string? CorrelationId,
    KycTier PreviousTier,
    KycTier NewTier,
    DateTimeOffset OccurredAt);

public enum KycRequestCreationOutcome
{
    Created,
    PendingAlreadyExists
}

public enum KycDecisionSaveOutcome
{
    Saved,
    ConcurrencyConflict
}
