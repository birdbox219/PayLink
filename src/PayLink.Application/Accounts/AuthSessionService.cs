using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IAuthSessionService
{
    Task<AuthResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken);
    Task<AuthResult> RefreshAsync(RefreshSessionCommand command, CancellationToken cancellationToken);
    Task<LogoutResult> LogoutAsync(LogoutSessionCommand command, CancellationToken cancellationToken);
}

public sealed record LoginCommand(
    string? Identifier,
    string? Email,
    string? Phone,
    string? Password);

public sealed record RefreshSessionCommand(string? RefreshToken);

public sealed record LogoutSessionCommand(
    string? RefreshToken,
    Guid? SessionFamilyId = null);

public sealed record AuthResult(
    AuthStatus Status,
    AuthenticatedSession? Session = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum AuthStatus
{
    Authenticated,
    ValidationFailed,
    Unauthorized,
    Forbidden
}

public sealed record AuthenticatedSession(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    Guid UserId,
    Guid SessionFamilyId,
    string Role,
    string KycTier,
    string AccountStatus);

public sealed record LogoutResult(
    LogoutStatus Status,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public enum LogoutStatus
{
    LoggedOut,
    ValidationFailed,
    Unauthorized
}

/// <summary>
/// Implements credential sign-in, rotating refresh token exchange with reuse-triggered family revocation,
/// and single-session logout.
/// </summary>
public sealed class AuthSessionService(
    IAuthSessionStore store,
    IPasswordHasher passwordHasher,
    IAccessTokenIssuer accessTokenIssuer,
    IRefreshTokenGenerator refreshTokenGenerator,
    TimeProvider clock) : IAuthSessionService
{
    public static readonly TimeSpan DefaultRefreshLifetime = TimeSpan.FromDays(7);

    public async Task<AuthResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var hasIdentifier = !string.IsNullOrWhiteSpace(command.Identifier)
            || !string.IsNullOrWhiteSpace(command.Email)
            || !string.IsNullOrWhiteSpace(command.Phone);
        if (!hasIdentifier)
        {
            fieldErrors["identifier"] = ["An email address or Egyptian mobile number is required."];
        }

        if (string.IsNullOrEmpty(command.Password))
        {
            fieldErrors["password"] = ["Password is required."];
        }

        if (fieldErrors.Count > 0)
        {
            return new AuthResult(
                AuthStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "Invalid login request.",
                FieldErrors: fieldErrors);
        }

        var user = await FindUserAsync(command, cancellationToken);
        if (user is null || !passwordHasher.Verify(command.Password!, user.PasswordHash))
        {
            return Unauthorized("invalid_credentials", "Invalid credentials.");
        }

        if (!user.Status.CanAuthenticate())
        {
            return Forbidden("account_suspended", "Account is not active.");
        }

        var now = clock.GetUtcNow();
        var refresh = refreshTokenGenerator.Generate();
        var refreshExpiresAt = now.Add(DefaultRefreshLifetime);
        var family = SessionFamily.CreateInitial(
            familyId: Guid.NewGuid(),
            sessionId: Guid.NewGuid(),
            userId: user.Id,
            refreshTokenHash: refresh.Hash,
            now: now,
            expiresAt: refreshExpiresAt);

        await store.CreateSessionFamilyAsync(family, cancellationToken);

        return IssueAuthenticatedSession(user, family.Id, refresh.Token, refreshExpiresAt, now);
    }

    public async Task<AuthResult> RefreshAsync(RefreshSessionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(command.RefreshToken))
        {
            return new AuthResult(
                AuthStatus.ValidationFailed,
                ErrorCode: "validation_failed",
                ErrorMessage: "Refresh token is required.",
                FieldErrors: new Dictionary<string, string[]>
                {
                    ["refreshToken"] = ["Refresh token is required."]
                });
        }

        var hash = refreshTokenGenerator.Hash(command.RefreshToken.Trim());

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var lookup = await store.FindSessionFamilyByRefreshHashAsync(hash, cancellationToken);
            if (lookup is null)
            {
                return Unauthorized("invalid_refresh_token", "Invalid refresh token.");
            }

            var now = clock.GetUtcNow();
            if (!lookup.User.Status.CanAuthenticate())
            {
                lookup.Family.RevokeFamily(now, "account_not_active");
                await SaveWithRetryAsync(lookup.Family, cancellationToken);
                return Forbidden("account_suspended", "Account is not active.");
            }

            var nextRefresh = refreshTokenGenerator.Generate();
            var nextRefreshExpiresAt = now.Add(DefaultRefreshLifetime);
            var rotation = lookup.Family.Rotate(
                sessionId: lookup.MatchedSessionId,
                nextSessionId: Guid.NewGuid(),
                nextRefreshTokenHash: nextRefresh.Hash,
                nextExpiresAt: nextRefreshExpiresAt,
                now: now);

            if (rotation.Status == SessionRotationStatus.Rotated)
            {
                var saveOutcome = await store.SaveSessionFamilyAsync(lookup.Family, cancellationToken);
                if (saveOutcome == SessionSaveOutcome.ConcurrencyConflict)
                {
                    continue;
                }

                return IssueAuthenticatedSession(lookup.User, lookup.Family.Id, nextRefresh.Token, nextRefreshExpiresAt, now);
            }

            if (rotation.Status == SessionRotationStatus.ReuseDetectedRevokedFamily)
            {
                await SaveWithRetryAsync(lookup.Family, cancellationToken);
                return Unauthorized("refresh_token_reused",
                    "Refresh token has already been used; session family has been revoked.");
            }

            return rotation.Status switch
            {
                SessionRotationStatus.SessionExpired => Unauthorized("refresh_token_expired",
                    "Refresh token has expired."),
                _ => Unauthorized("session_revoked", "Session has been revoked.")
            };
        }

        return Unauthorized("session_revoked", "Session has been revoked.");
    }

    public async Task<LogoutResult> LogoutAsync(LogoutSessionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!string.IsNullOrWhiteSpace(command.RefreshToken))
        {
            var hash = refreshTokenGenerator.Hash(command.RefreshToken.Trim());
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var lookup = await store.FindSessionFamilyByRefreshHashAsync(hash, cancellationToken);
                if (lookup is null)
                {
                    return new LogoutResult(LogoutStatus.Unauthorized, "invalid_refresh_token",
                        "Invalid refresh token.");
                }

                var now = clock.GetUtcNow();
                var outcome = lookup.Family.Logout(lookup.MatchedSessionId, now);
                if (outcome == SessionLogoutResult.SessionNotFound)
                {
                    return new LogoutResult(LogoutStatus.Unauthorized, "invalid_refresh_token",
                        "Invalid refresh token.");
                }

                if (outcome != SessionLogoutResult.AlreadyRevoked)
                {
                    var saveOutcome = await store.SaveSessionFamilyAsync(lookup.Family, cancellationToken);
                    if (saveOutcome == SessionSaveOutcome.ConcurrencyConflict)
                    {
                        continue;
                    }
                }

                return outcome == SessionLogoutResult.ReuseDetectedRevokedFamily
                    ? new LogoutResult(LogoutStatus.Unauthorized, "refresh_token_reused",
                        "Refresh token has already been used; session family has been revoked.")
                    : new LogoutResult(LogoutStatus.LoggedOut);
            }

            return new LogoutResult(LogoutStatus.LoggedOut);
        }

        if (command.SessionFamilyId is { } familyId && familyId != Guid.Empty)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var lookup = await store.FindSessionFamilyByIdAsync(familyId, cancellationToken);
                if (lookup is null)
                {
                    return new LogoutResult(LogoutStatus.Unauthorized, "invalid_session",
                        "Session was not found.");
                }

                if (!lookup.Family.IsRevoked)
                {
                    lookup.Family.RevokeFamily(clock.GetUtcNow(), "logout");
                    var saveOutcome = await store.SaveSessionFamilyAsync(lookup.Family, cancellationToken);
                    if (saveOutcome == SessionSaveOutcome.ConcurrencyConflict)
                    {
                        continue;
                    }
                }

                return new LogoutResult(LogoutStatus.LoggedOut);
            }

            return new LogoutResult(LogoutStatus.LoggedOut);
        }

        return new LogoutResult(LogoutStatus.ValidationFailed, "validation_failed",
            "Refresh token or active session is required to log out.");
    }

    private async Task<UserAccountRecord?> FindUserAsync(LoginCommand command, CancellationToken cancellationToken)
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

        var identifier = command.Identifier;
        if (EmailAddress.TryParse(identifier, out var parsedEmail))
        {
            return await store.FindUserByEmailAsync(parsedEmail, cancellationToken);
        }

        if (PhoneNumber.TryParse(identifier, out var parsedPhone))
        {
            return await store.FindUserByPhoneAsync(parsedPhone, cancellationToken);
        }

        return null;
    }

    private async Task SaveWithRetryAsync(SessionFamily family, CancellationToken cancellationToken)
    {
        var outcome = await store.SaveSessionFamilyAsync(family, cancellationToken);
        if (outcome == SessionSaveOutcome.ConcurrencyConflict)
        {
            var reloaded = await store.FindSessionFamilyByIdAsync(family.Id, cancellationToken);
            if (reloaded is not null && !reloaded.Family.IsRevoked)
            {
                reloaded.Family.RevokeFamily(clock.GetUtcNow(), family.RevocationReason ?? "refresh_token_reuse");
                await store.SaveSessionFamilyAsync(reloaded.Family, cancellationToken);
            }
        }
    }

    private AuthResult IssueAuthenticatedSession(
        UserAccountRecord user,
        Guid sessionFamilyId,
        string refreshToken,
        DateTimeOffset refreshExpiresAt,
        DateTimeOffset now)
    {
        var accessToken = accessTokenIssuer.Issue(new AccessTokenDescriptor(
            UserId: user.Id,
            SessionFamilyId: sessionFamilyId,
            Role: user.Role,
            KycTier: user.KycTier,
            IssuedAt: now));

        return new AuthResult(
            AuthStatus.Authenticated,
            Session: new AuthenticatedSession(
                AccessToken: accessToken.Token,
                AccessTokenExpiresAt: accessToken.ExpiresAt,
                RefreshToken: refreshToken,
                RefreshTokenExpiresAt: refreshExpiresAt,
                UserId: user.Id,
                SessionFamilyId: sessionFamilyId,
                Role: user.Role.ToString(),
                KycTier: user.KycTier.ToString(),
                AccountStatus: user.Status.ToString()));
    }

    private static AuthResult Unauthorized(string code, string message) =>
        new(AuthStatus.Unauthorized, ErrorCode: code, ErrorMessage: message);

    private static AuthResult Forbidden(string code, string message) =>
        new(AuthStatus.Forbidden, ErrorCode: code, ErrorMessage: message);
}
