using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Persistence port for user credential lookup and session family lifecycle operations.
/// </summary>
public interface IAuthSessionStore
{
    Task<UserAccountRecord?> FindUserByEmailAsync(EmailAddress email, CancellationToken cancellationToken);
    Task<UserAccountRecord?> FindUserByPhoneAsync(PhoneNumber phone, CancellationToken cancellationToken);

    Task CreateSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken);

    Task<SessionFamilyLookup?> FindSessionFamilyByRefreshHashAsync(
        string refreshTokenHash,
        CancellationToken cancellationToken);

    Task<SessionFamilyLookup?> FindSessionFamilyByIdAsync(
        Guid familyId,
        CancellationToken cancellationToken);

    Task<SessionSaveOutcome> SaveSessionFamilyAsync(
        SessionFamily family,
        CancellationToken cancellationToken);
}

public sealed record UserAccountRecord(
    Guid Id,
    string Name,
    EmailAddress Email,
    PhoneNumber Phone,
    string PasswordHash,
    AccountRole Role,
    KycTier KycTier,
    AccountStatus Status);

public sealed record SessionFamilyLookup(
    SessionFamily Family,
    Guid MatchedSessionId,
    UserAccountRecord User);

public enum SessionSaveOutcome
{
    Saved,
    ConcurrencyConflict
}
