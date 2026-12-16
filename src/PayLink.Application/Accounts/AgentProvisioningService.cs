using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IAgentProvisioningService
{
    Task<ProvisionAgentResult> ProvisionAsync(
        ProvisionAgentCommand command,
        CancellationToken cancellationToken);
}

public interface IAgentProvisioningStore
{
    Task<AccountRegistrationOutcome> CreateAgentWithFloatAsync(
        NewAgentAccount agent,
        CancellationToken cancellationToken);
}

public sealed record ProvisionAgentCommand(
    Guid AdminActorId,
    string? Name,
    string? Email,
    string? Phone,
    string? Password,
    string? CorrelationId);

public sealed record NewAgentAccount(
    Guid UserId,
    Guid WalletId,
    Guid AdminActorId,
    string Name,
    EmailAddress Email,
    PhoneNumber Phone,
    string PasswordHash,
    string Currency,
    string? CorrelationId,
    DateTimeOffset CreatedAt);

public sealed record ProvisionAgentResult(
    RegisterCustomerStatus Status,
    RegisteredCustomer? Agent = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

/// <summary>
/// Admin-only provisioning for Verified retail agents with an empty EGP float wallet.
/// </summary>
public sealed class AgentProvisioningService(
    IAgentProvisioningStore store,
    IPasswordHasher passwordHasher,
    TimeProvider clock) : IAgentProvisioningService
{
    public async Task<ProvisionAgentResult> ProvisionAsync(
        ProvisionAgentCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        var trimmedName = command.Name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > CustomerRegistrationService.MaxNameLength)
        {
            fieldErrors["name"] = [$"Name is required and must be at most {CustomerRegistrationService.MaxNameLength} characters."];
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
            || command.Password.Length < CustomerRegistrationService.MinPasswordLength
            || command.Password.Length > CustomerRegistrationService.MaxPasswordLength)
        {
            fieldErrors["password"] = [$"Password must be between {CustomerRegistrationService.MinPasswordLength} and {CustomerRegistrationService.MaxPasswordLength} characters."];
        }

        if (fieldErrors.Count > 0)
        {
            return new ProvisionAgentResult(
                RegisterCustomerStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "One or more agent provisioning fields are invalid.",
                FieldErrors: fieldErrors);
        }

        var now = clock.GetUtcNow();
        var passwordHash = passwordHasher.Hash(command.Password!);
        var agent = new NewAgentAccount(
            UserId: Guid.NewGuid(),
            WalletId: Guid.NewGuid(),
            AdminActorId: command.AdminActorId,
            Name: trimmedName!,
            Email: normalizedEmail!,
            Phone: normalizedPhone!,
            PasswordHash: passwordHash,
            Currency: CurrencyCodes.Egp,
            CorrelationId: command.CorrelationId,
            CreatedAt: now);

        var outcome = await store.CreateAgentWithFloatAsync(agent, cancellationToken);
        return outcome switch
        {
            AccountRegistrationOutcome.Created => new ProvisionAgentResult(
                RegisterCustomerStatus.Created,
                Agent: new RegisteredCustomer(
                    UserId: agent.UserId,
                    WalletId: agent.WalletId,
                    Name: agent.Name,
                    Email: agent.Email.Value,
                    Phone: agent.Phone.Value,
                    Role: AccountRole.Agent.ToString(),
                    KycLevel: KycTier.Verified.ToString(),
                    Status: AccountStatus.Active.ToString(),
                    Currency: agent.Currency,
                    AvailableBalance: 0.00m,
                    HeldBalance: 0.00m,
                    CreatedAt: agent.CreatedAt)),

            AccountRegistrationOutcome.DuplicatePhone => new ProvisionAgentResult(
                RegisterCustomerStatus.DuplicateIdentity,
                ErrorCode: "duplicate_phone",
                ErrorMessage: "An account with this phone number already exists."),

            AccountRegistrationOutcome.DuplicateEmail => new ProvisionAgentResult(
                RegisterCustomerStatus.DuplicateIdentity,
                ErrorCode: "duplicate_email",
                ErrorMessage: "An account with this email address already exists."),

            _ => new ProvisionAgentResult(
                RegisterCustomerStatus.DuplicateIdentity,
                ErrorCode: "duplicate_identity",
                ErrorMessage: "An account with this phone number or email address already exists.")
        };
    }
}
