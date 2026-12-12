using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface ICustomerRegistrationService
{
    Task<RegisterCustomerResult> RegisterAsync(
        RegisterCustomerCommand command,
        CancellationToken cancellationToken);
}

public sealed record RegisterCustomerCommand(
    string? Name,
    string? Email,
    string? Phone,
    string? Password);

public sealed record RegisterCustomerResult(
    RegisterCustomerStatus Status,
    RegisteredCustomer? Customer = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum RegisterCustomerStatus
{
    Created,
    ValidationFailed,
    DuplicateIdentity
}

public sealed record RegisteredCustomer(
    Guid UserId,
    Guid WalletId,
    string Name,
    string Email,
    string Phone,
    string Role,
    string KycLevel,
    string Status,
    string Currency,
    decimal AvailableBalance,
    decimal HeldBalance,
    DateTimeOffset CreatedAt);

/// <summary>
/// Coordinates customer registration, normalizing identity fields and atomically creating an Active Basic customer and empty EGP wallet.
/// </summary>
public sealed class CustomerRegistrationService(
    IAccountRegistrationStore store,
    IPasswordHasher passwordHasher,
    TimeProvider clock) : ICustomerRegistrationService
{
    public const int MaxNameLength = 120;
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 128;

    public async Task<RegisterCustomerResult> RegisterAsync(
        RegisterCustomerCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        var trimmedName = command.Name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > MaxNameLength)
        {
            fieldErrors["name"] = [$"Name is required and must be at most {MaxNameLength} characters."];
        }

        if (!EmailAddress.TryParse(command.Email, out var normalizedEmail))
        {
            fieldErrors["email"] = ["A valid email address is required."];
        }

        if (!PhoneNumber.TryParse(command.Phone, out var normalizedPhone))
        {
            fieldErrors["phone"] = ["A valid Egyptian mobile number (01..., 00201..., or +201...) is required."];
        }

        if (string.IsNullOrWhiteSpace(command.Password)
            || command.Password.Length < MinPasswordLength
            || command.Password.Length > MaxPasswordLength)
        {
            fieldErrors["password"] = [$"Password must be between {MinPasswordLength} and {MaxPasswordLength} characters."];
        }

        if (fieldErrors.Count > 0)
        {
            return new RegisterCustomerResult(
                RegisterCustomerStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "One or more registration fields are invalid.",
                FieldErrors: fieldErrors);
        }

        var now = clock.GetUtcNow();
        var passwordHash = passwordHasher.Hash(command.Password!);
        var account = new NewCustomerAccount(
            UserId: Guid.NewGuid(),
            WalletId: Guid.NewGuid(),
            Name: trimmedName!,
            Email: normalizedEmail!,
            Phone: normalizedPhone!,
            PasswordHash: passwordHash,
            Role: AccountRole.Customer,
            KycTier: KycTier.Basic,
            Status: AccountStatus.Active,
            Currency: CurrencyCodes.Egp,
            CreatedAt: now);

        var outcome = await store.CreateCustomerWithWalletAsync(account, cancellationToken);
        return outcome switch
        {
            AccountRegistrationOutcome.Created => new RegisterCustomerResult(
                RegisterCustomerStatus.Created,
                Customer: new RegisteredCustomer(
                    UserId: account.UserId,
                    WalletId: account.WalletId,
                    Name: account.Name,
                    Email: account.Email.Value,
                    Phone: account.Phone.Value,
                    Role: account.Role.ToString(),
                    KycLevel: account.KycTier.ToString(),
                    Status: account.Status.ToString(),
                    Currency: account.Currency,
                    AvailableBalance: 0.00m,
                    HeldBalance: 0.00m,
                    CreatedAt: account.CreatedAt)),

            AccountRegistrationOutcome.DuplicatePhone => Duplicate("duplicate_phone",
                "An account with this phone number already exists."),

            AccountRegistrationOutcome.DuplicateEmail => Duplicate("duplicate_email",
                "An account with this email address already exists."),

            _ => Duplicate("duplicate_identity",
                "An account with this phone number or email address already exists.")
        };
    }

    private static RegisterCustomerResult Duplicate(string code, string message) =>
        new(
            RegisterCustomerStatus.DuplicateIdentity,
            ErrorCode: code,
            ErrorMessage: message);
}
