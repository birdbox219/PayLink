using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Persistence port for single-use password recovery tokens, atomic password updates, and session revocation.
/// </summary>
public interface IPasswordResetStore
{
    Task<UserAccountRecord?> FindUserByEmailAsync(EmailAddress email, CancellationToken cancellationToken);
    Task<UserAccountRecord?> FindUserByPhoneAsync(PhoneNumber phone, CancellationToken cancellationToken);

    Task CreateTokenAsync(PasswordResetToken token, CancellationToken cancellationToken);

    Task<PasswordResetTokenLookup?> FindTokenWithUserAsync(
        string tokenHash,
        CancellationToken cancellationToken);

    Task<PasswordResetSaveOutcome> ConfirmResetAsync(
        PasswordResetToken token,
        string newPasswordHash,
        PasswordResetAuditEntry audit,
        DateTimeOffset revokedAt,
        CancellationToken cancellationToken);
}

/// <summary>
/// Delivers a single-use expiring password reset credential through the configured mock notification channel.
/// </summary>
public interface IPasswordResetNotifier
{
    Task SendResetTokenAsync(
        UserAccountRecord user,
        string rawResetToken,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken);
}

public sealed record PasswordResetTokenLookup(
    PasswordResetToken Token,
    UserAccountRecord User);

public sealed record PasswordResetAuditEntry(
    Guid AuditId,
    Guid ActorUserId,
    string EntityType,
    string EntityRef,
    string Action,
    string? CorrelationId,
    DateTimeOffset OccurredAt);

public enum PasswordResetSaveOutcome
{
    Saved,
    ConcurrencyConflict
}
