using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IPasswordResetService
{
    Task<RequestPasswordResetResult> RequestResetAsync(
        RequestPasswordResetCommand command,
        CancellationToken cancellationToken);

    Task<ConfirmPasswordResetResult> ConfirmResetAsync(
        ConfirmPasswordResetCommand command,
        CancellationToken cancellationToken);
}

public sealed record RequestPasswordResetCommand(
    string? Address = null,
    string? Identifier = null,
    string? Email = null,
    string? Phone = null);

public sealed record ConfirmPasswordResetCommand(
    string? Token,
    string? NewPassword,
    string? CorrelationId = null);

public sealed record RequestPasswordResetResult(
    RequestPasswordResetStatus Status,
    string? Message = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum RequestPasswordResetStatus
{
    Accepted,
    ValidationFailed
}

public sealed record ConfirmPasswordResetResult(
    ConfirmPasswordResetStatus Status,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum ConfirmPasswordResetStatus
{
    Confirmed,
    ValidationFailed,
    Unauthorized,
    Forbidden
}

/// <summary>
/// Coordinates US-39 password recovery: enumeration-safe 202 acceptance, mock-channel delivery of single-use
/// expiring tokens, atomic password update, and revocation of all existing sessions without altering wallet ownership.
/// </summary>
public sealed class PasswordResetService(
    IPasswordResetStore store,
    IPasswordResetNotifier notifier,
    IPasswordHasher passwordHasher,
    IRefreshTokenGenerator tokenGenerator,
    TimeProvider clock) : IPasswordResetService
{
    public const string AcceptedMessage =
        "If an account matches the provided address, a password reset instruction has been sent.";

    public static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromMinutes(15);

    public async Task<RequestPasswordResetResult> RequestResetAsync(
        RequestPasswordResetCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var rawAddress = FirstNonEmpty(command.Address, command.Identifier, command.Email, command.Phone);
        if (rawAddress is null)
        {
            return new RequestPasswordResetResult(
                RequestPasswordResetStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "An email address or Egyptian mobile number is required.",
                FieldErrors: new Dictionary<string, string[]>
                {
                    ["address"] = ["An email address or Egyptian mobile number is required."]
                });
        }

        var user = await FindUserAsync(command, rawAddress, cancellationToken);
        if (user is not null && user.Status.CanAuthenticate())
        {
            var now = clock.GetUtcNow();
            var generated = tokenGenerator.Generate();
            var resetToken = PasswordResetToken.Create(
                tokenHash: generated.Hash,
                userId: user.Id,
                now: now,
                lifetime: DefaultTokenLifetime);

            await store.CreateTokenAsync(resetToken, cancellationToken);
            await notifier.SendResetTokenAsync(user, generated.Token, resetToken.ExpiresAt, cancellationToken);
        }

        return new RequestPasswordResetResult(
            RequestPasswordResetStatus.Accepted,
            Message: AcceptedMessage);
    }

    public async Task<ConfirmPasswordResetResult> ConfirmResetAsync(
        ConfirmPasswordResetCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(command.Token))
        {
            fieldErrors["token"] = ["Reset token is required."];
        }

        if (string.IsNullOrWhiteSpace(command.NewPassword)
            || command.NewPassword.Length < CustomerRegistrationService.MinPasswordLength
            || command.NewPassword.Length > CustomerRegistrationService.MaxPasswordLength)
        {
            fieldErrors["newPassword"] =
            [
                $"Password must be between {CustomerRegistrationService.MinPasswordLength} and {CustomerRegistrationService.MaxPasswordLength} characters."
            ];
        }

        if (fieldErrors.Count > 0)
        {
            return new ConfirmPasswordResetResult(
                ConfirmPasswordResetStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "Invalid password reset confirmation request.",
                FieldErrors: fieldErrors);
        }

        var tokenHash = tokenGenerator.Hash(command.Token!.Trim());
        var lookup = await store.FindTokenWithUserAsync(tokenHash, cancellationToken);
        if (lookup is null)
        {
            return new ConfirmPasswordResetResult(
                ConfirmPasswordResetStatus.Unauthorized,
                ErrorCode: "invalid_reset_token",
                ErrorMessage: "Invalid or expired password reset token.");
        }

        if (!lookup.User.Status.CanAuthenticate())
        {
            return new ConfirmPasswordResetResult(
                ConfirmPasswordResetStatus.Forbidden,
                ErrorCode: "account_suspended",
                ErrorMessage: "Account is not active.");
        }

        var now = clock.GetUtcNow();
        var consumeStatus = lookup.Token.Consume(now);
        switch (consumeStatus)
        {
            case PasswordResetConsumeStatus.AlreadyUsed:
                return new ConfirmPasswordResetResult(
                    ConfirmPasswordResetStatus.Unauthorized,
                    ErrorCode: "reset_token_already_used",
                    ErrorMessage: "Password reset token has already been used.");

            case PasswordResetConsumeStatus.Expired:
                return new ConfirmPasswordResetResult(
                    ConfirmPasswordResetStatus.Unauthorized,
                    ErrorCode: "reset_token_expired",
                    ErrorMessage: "Password reset token has expired.");
        }

        var newPasswordHash = passwordHasher.Hash(command.NewPassword!);
        var audit = new PasswordResetAuditEntry(
            AuditId: Guid.NewGuid(),
            ActorUserId: lookup.User.Id,
            EntityType: "User",
            EntityRef: lookup.User.Id.ToString(),
            Action: "password_reset_confirmed",
            CorrelationId: command.CorrelationId,
            OccurredAt: now);

        var saveOutcome = await store.ConfirmResetAsync(
            lookup.Token,
            newPasswordHash,
            audit,
            now,
            cancellationToken);

        if (saveOutcome == PasswordResetSaveOutcome.ConcurrencyConflict)
        {
            return new ConfirmPasswordResetResult(
                ConfirmPasswordResetStatus.Unauthorized,
                ErrorCode: "reset_token_already_used",
                ErrorMessage: "Password reset token has already been used.");
        }

        return new ConfirmPasswordResetResult(ConfirmPasswordResetStatus.Confirmed);
    }

    private async Task<UserAccountRecord?> FindUserAsync(
        RequestPasswordResetCommand command,
        string rawAddress,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(command.Email))
        {
            return EmailAddress.TryParse(command.Email, out var email)
                ? await store.FindUserByEmailAsync(email, cancellationToken)
                : null;
        }

        if (!string.IsNullOrWhiteSpace(command.Phone))
        {
            return PhoneNumber.TryParse(command.Phone, out var phone)
                ? await store.FindUserByPhoneAsync(phone, cancellationToken)
                : null;
        }

        if (EmailAddress.TryParse(rawAddress, out var parsedEmail))
        {
            return await store.FindUserByEmailAsync(parsedEmail, cancellationToken);
        }

        if (PhoneNumber.TryParse(rawAddress, out var parsedPhone))
        {
            return await store.FindUserByPhoneAsync(parsedPhone, cancellationToken);
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
