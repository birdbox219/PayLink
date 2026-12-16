namespace PayLink.Domain.Accounts;

/// <summary>
/// Represents a single-use, expiring password recovery token bound to a user account.
/// </summary>
public sealed class PasswordResetToken
{
    public PasswordResetToken(
        string tokenHash,
        Guid userId,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        DateTimeOffset? usedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User id cannot be empty.", nameof(userId));
        }

        if (expiresAt <= createdAt)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "Expiration must be after creation.");
        }

        TokenHash = tokenHash;
        UserId = userId;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
        UsedAt = usedAt;
    }

    public string TokenHash { get; }
    public Guid UserId { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset ExpiresAt { get; }
    public DateTimeOffset? UsedAt { get; private set; }

    public bool IsUsed => UsedAt is not null;

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt <= now;

    public static PasswordResetToken Create(
        string tokenHash,
        Guid userId,
        DateTimeOffset now,
        TimeSpan lifetime)
    {
        if (lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Lifetime must be positive.");
        }

        return new PasswordResetToken(
            tokenHash: tokenHash,
            userId: userId,
            createdAt: now,
            expiresAt: now.Add(lifetime),
            usedAt: null);
    }

    public PasswordResetConsumeStatus Consume(DateTimeOffset now)
    {
        if (IsUsed)
        {
            return PasswordResetConsumeStatus.AlreadyUsed;
        }

        if (IsExpiredAt(now))
        {
            return PasswordResetConsumeStatus.Expired;
        }

        UsedAt = now;
        return PasswordResetConsumeStatus.Consumed;
    }
}

public enum PasswordResetConsumeStatus
{
    Consumed,
    AlreadyUsed,
    Expired
}
