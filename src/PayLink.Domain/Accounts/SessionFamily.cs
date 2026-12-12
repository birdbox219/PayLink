namespace PayLink.Domain.Accounts;

/// <summary>
/// Represents a login token family enforcing single-use refresh rotation, logout revocation,
/// and whole-family revocation on retired refresh token replay.
/// </summary>
public sealed class SessionFamily
{
    private readonly List<RefreshSession> sessions;

    public SessionFamily(
        Guid id,
        Guid userId,
        DateTimeOffset createdAt,
        DateTimeOffset? revokedAt,
        string? revocationReason,
        IEnumerable<RefreshSession> sessions)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Session family id cannot be empty.", nameof(id));
        }

        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User id cannot be empty.", nameof(userId));
        }

        Id = id;
        UserId = userId;
        CreatedAt = createdAt;
        RevokedAt = revokedAt;
        RevocationReason = revocationReason;
        this.sessions = [.. sessions];
    }

    public Guid Id { get; }
    public Guid UserId { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? RevocationReason { get; private set; }
    public IReadOnlyList<RefreshSession> Sessions => sessions;
    public bool IsRevoked => RevokedAt is not null;

    public static SessionFamily CreateInitial(
        Guid familyId,
        Guid sessionId,
        Guid userId,
        string refreshTokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshTokenHash);
        if (expiresAt <= now)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "Session expiration must be in the future.");
        }

        var initialSession = new RefreshSession(
            id: sessionId,
            familyId: familyId,
            userId: userId,
            refreshTokenHash: refreshTokenHash,
            createdAt: now,
            expiresAt: expiresAt,
            retiredAt: null,
            revokedAt: null,
            replacedBySessionId: null);

        return new SessionFamily(familyId, userId, now, null, null, [initialSession]);
    }

    public SessionRotationResult Rotate(
        Guid sessionId,
        Guid nextSessionId,
        string nextRefreshTokenHash,
        DateTimeOffset nextExpiresAt,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nextRefreshTokenHash);
        if (nextSessionId == Guid.Empty)
        {
            throw new ArgumentException("Next session id cannot be empty.", nameof(nextSessionId));
        }

        if (nextExpiresAt <= now)
        {
            throw new ArgumentOutOfRangeException(nameof(nextExpiresAt), "Next expiration must be in the future.");
        }

        var current = sessions.SingleOrDefault(session => session.Id == sessionId);
        if (current is null)
        {
            return new SessionRotationResult(SessionRotationStatus.SessionNotFound);
        }

        // Replay of a retired refresh credential revokes the entire token family.
        if (current.IsRetired)
        {
            RevokeFamily(now, "refresh_token_reuse");
            return new SessionRotationResult(SessionRotationStatus.ReuseDetectedRevokedFamily);
        }

        if (IsRevoked || current.IsRevoked)
        {
            return new SessionRotationResult(SessionRotationStatus.SessionRevoked);
        }

        if (current.IsExpiredAt(now))
        {
            return new SessionRotationResult(SessionRotationStatus.SessionExpired);
        }

        current.Retire(nextSessionId, now);
        var nextSession = new RefreshSession(
            id: nextSessionId,
            familyId: Id,
            userId: UserId,
            refreshTokenHash: nextRefreshTokenHash,
            createdAt: now,
            expiresAt: nextExpiresAt,
            retiredAt: null,
            revokedAt: null,
            replacedBySessionId: null);
        sessions.Add(nextSession);

        return new SessionRotationResult(SessionRotationStatus.Rotated, current, nextSession);
    }

    public SessionLogoutResult Logout(Guid sessionId, DateTimeOffset now)
    {
        var current = sessions.SingleOrDefault(session => session.Id == sessionId);
        if (current is null)
        {
            return SessionLogoutResult.SessionNotFound;
        }

        if (current.IsRetired)
        {
            RevokeFamily(now, "refresh_token_reuse");
            return SessionLogoutResult.ReuseDetectedRevokedFamily;
        }

        if (current.IsRevoked)
        {
            return SessionLogoutResult.AlreadyRevoked;
        }

        current.Revoke(now);
        return SessionLogoutResult.Revoked;
    }

    public void RevokeFamily(DateTimeOffset now, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        RevokedAt ??= now;
        RevocationReason ??= reason;

        foreach (var session in sessions)
        {
            if (!session.IsRevoked)
            {
                session.Revoke(now);
            }
        }
    }
}

public sealed class RefreshSession
{
    public RefreshSession(
        Guid id,
        Guid familyId,
        Guid userId,
        string refreshTokenHash,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        DateTimeOffset? retiredAt,
        DateTimeOffset? revokedAt,
        Guid? replacedBySessionId)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Session id cannot be empty.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(refreshTokenHash);

        Id = id;
        FamilyId = familyId;
        UserId = userId;
        RefreshTokenHash = refreshTokenHash;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
        RetiredAt = retiredAt;
        RevokedAt = revokedAt;
        ReplacedBySessionId = replacedBySessionId;
    }

    public Guid Id { get; }
    public Guid FamilyId { get; }
    public Guid UserId { get; }
    public string RefreshTokenHash { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset ExpiresAt { get; }
    public DateTimeOffset? RetiredAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? ReplacedBySessionId { get; private set; }

    public bool IsRetired => RetiredAt is not null;
    public bool IsRevoked => RevokedAt is not null;

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt <= now;

    internal void Retire(Guid replacedBySessionId, DateTimeOffset now)
    {
        RetiredAt = now;
        ReplacedBySessionId = replacedBySessionId;
    }

    internal void Revoke(DateTimeOffset now)
    {
        RevokedAt ??= now;
    }
}

public enum SessionRotationStatus
{
    Rotated,
    ReuseDetectedRevokedFamily,
    SessionRevoked,
    SessionExpired,
    SessionNotFound
}

public sealed record SessionRotationResult(
    SessionRotationStatus Status,
    RefreshSession? RetiredSession = null,
    RefreshSession? IssuedSession = null);

public enum SessionLogoutResult
{
    Revoked,
    AlreadyRevoked,
    ReuseDetectedRevokedFamily,
    SessionNotFound
}
