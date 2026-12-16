using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Atomically persists an admin-provisioned verified agent, their empty EGP float wallet, and an audit log entry.
/// </summary>
public interface IAgentProvisioningStore
{
    Task<AccountRegistrationOutcome> CreateAgentWithFloatAndAuditAsync(
        NewAgentAccount account,
        AgentProvisioningAuditEntry audit,
        CancellationToken cancellationToken);
}

public sealed record NewAgentAccount(
    Guid UserId,
    Guid WalletId,
    string Name,
    EmailAddress Email,
    PhoneNumber Phone,
    string PasswordHash,
    AccountRole Role,
    KycTier KycTier,
    AccountStatus Status,
    string Currency,
    DateTimeOffset CreatedAt);

public sealed record AgentProvisioningAuditEntry(
    Guid AuditId,
    Guid ActorUserId,
    string EntityType,
    string EntityRef,
    string Action,
    string? CorrelationId,
    string MaskedEmail,
    string MaskedPhone,
    Guid WalletId,
    AccountRole Role,
    KycTier KycTier,
    DateTimeOffset OccurredAt);
