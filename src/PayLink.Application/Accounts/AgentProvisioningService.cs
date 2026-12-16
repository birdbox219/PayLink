using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IAgentProvisioningService
{
    Task<ProvisionAgentResult> ProvisionAsync(
        ProvisionAgentCommand command,
        CancellationToken cancellationToken);
}

public sealed record ProvisionAgentCommand(
    Guid AdminUserId,
    string? Name,
    string? Email,
    string? Phone,
    string? Password,
    string? CorrelationId = null);

public sealed record ProvisionAgentResult(
    ProvisionAgentStatus Status,
    ProvisionedAgent? Agent = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum ProvisionAgentStatus
{
    Created,
    ValidationFailed,
    DuplicateIdentity,
    Forbidden
}

public sealed record ProvisionedAgent(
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
/// Coordinates US-35 admin agent provisioning: normalizes synthetic agent identity, creates an Active Verified
/// Agent with an empty EGP float wallet, and records a masked audit entry.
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

        if (command.AdminUserId == Guid.Empty)
        {
            return new ProvisionAgentResult(
                ProvisionAgentStatus.Forbidden,
                ErrorCode: "forbidden",
                ErrorMessage: "An authenticated Admin identity is required.");
        }

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        var trimmedName = command.Name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > CustomerRegistrationService.MaxNameLength)
        {
            fieldErrors["name"] =
                [$"Name is required and must be at most {CustomerRegistrationService.MaxNameLength} characters."];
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
            fieldErrors["password"] =
            [
                $"Password must be between {CustomerRegistrationService.MinPasswordLength} and {CustomerRegistrationService.MaxPasswordLength} characters."
            ];
        }

        if (fieldErrors.Count > 0)
        {
            return new ProvisionAgentResult(
                ProvisionAgentStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "One or more agent provisioning fields are invalid.",
                FieldErrors: fieldErrors);
        }

        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        var passwordHash = passwordHasher.Hash(command.Password!);

        var account = new NewAgentAccount(
            UserId: userId,
            WalletId: walletId,
            Name: trimmedName!,
            Email: normalizedEmail!,
            Phone: normalizedPhone!,
            PasswordHash: passwordHash,
            Role: AccountRole.Agent,
            KycTier: KycTier.Verified,
            Status: AccountStatus.Active,
            Currency: CurrencyCodes.Egp,
            CreatedAt: now);

        var audit = new AgentProvisioningAuditEntry(
            AuditId: Guid.NewGuid(),
            ActorUserId: command.AdminUserId,
            EntityType: "AgentAccount",
            EntityRef: userId.ToString(),
            Action: "agent_provisioned",
            CorrelationId: command.CorrelationId,
            MaskedEmail: MaskEmail(normalizedEmail!.Value),
            MaskedPhone: MaskPhone(normalizedPhone!.Value),
            WalletId: walletId,
            Role: AccountRole.Agent,
            KycTier: KycTier.Verified,
            OccurredAt: now);

        var outcome = await store.CreateAgentWithFloatAndAuditAsync(account, audit, cancellationToken);
        return outcome switch
        {
            AccountRegistrationOutcome.Created => new ProvisionAgentResult(
                ProvisionAgentStatus.Created,
                Agent: new ProvisionedAgent(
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

    private static ProvisionAgentResult Duplicate(string code, string message) =>
        new(
            ProvisionAgentStatus.DuplicateIdentity,
            ErrorCode: code,
            ErrorMessage: message);

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
        {
            return at < 0 ? "***" : string.Concat("***", email.AsSpan(at));
        }

        return string.Concat(email.AsSpan(0, 1), "***", email.AsSpan(at));
    }

    private static string MaskPhone(string e164Phone) =>
        e164Phone.Length <= 6
            ? "***"
            : string.Concat(e164Phone.AsSpan(0, 5), "****", e164Phone.AsSpan(e164Phone.Length - 2));
}
