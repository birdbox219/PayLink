using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Persists a newly registered customer and their initial empty wallet atomically.
/// </summary>
public interface IAccountRegistrationStore
{
    Task<AccountRegistrationOutcome> CreateCustomerWithWalletAsync(
        NewCustomerAccount account,
        CancellationToken cancellationToken);
}

public sealed record NewCustomerAccount(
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

public enum AccountRegistrationOutcome
{
    Created,
    DuplicatePhone,
    DuplicateEmail,
    DuplicateIdentity
}
