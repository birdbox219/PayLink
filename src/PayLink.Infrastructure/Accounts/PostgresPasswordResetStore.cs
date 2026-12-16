using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresPasswordResetStore(PayLinkDbContext database) : IPasswordResetStore
{
    public async Task<UserAccountRecord?> FindUserByEmailAsync(EmailAddress email, CancellationToken cancellationToken)
    {
        var row = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(user => user.NormalizedEmail == email.Value, cancellationToken);
        return row is null ? null : MapUser(row);
    }

    public async Task<UserAccountRecord?> FindUserByPhoneAsync(PhoneNumber phone, CancellationToken cancellationToken)
    {
        var row = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(user => user.NormalizedPhone == phone.Value, cancellationToken);
        return row is null ? null : MapUser(row);
    }

    public async Task CreateTokenAsync(PasswordResetToken token, CancellationToken cancellationToken)
    {
        database.RecoveryTokens.Add(new RecoveryTokenRow
        {
            TokenHash = token.TokenHash,
            UserId = token.UserId,
            CreatedAt = token.CreatedAt,
            ExpiresAt = token.ExpiresAt,
            UsedAt = token.UsedAt,
            Version = 1
        });

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<PasswordResetTokenLookup?> FindTokenWithUserAsync(
        string tokenHash,
        CancellationToken cancellationToken)
    {
        var tokenRow = await database.RecoveryTokens.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TokenHash == tokenHash, cancellationToken);
        if (tokenRow is null)
        {
            return null;
        }

        var userRow = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == tokenRow.UserId, cancellationToken);
        if (userRow is null)
        {
            return null;
        }

        var token = new PasswordResetToken(
            tokenHash: tokenRow.TokenHash,
            userId: tokenRow.UserId,
            createdAt: tokenRow.CreatedAt,
            expiresAt: tokenRow.ExpiresAt,
            usedAt: tokenRow.UsedAt);

        return new PasswordResetTokenLookup(token, MapUser(userRow));
    }

    public async Task<PasswordResetSaveOutcome> ConfirmResetAsync(
        PasswordResetToken token,
        string newPasswordHash,
        PasswordResetAuditEntry audit,
        DateTimeOffset revokedAt,
        CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);

        var updatedTokens = await database.RecoveryTokens
            .Where(row => row.TokenHash == token.TokenHash && row.UsedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.UsedAt, token.UsedAt)
                .SetProperty(row => row.Version, row => row.Version + 1),
                cancellationToken);

        if (updatedTokens != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return PasswordResetSaveOutcome.ConcurrencyConflict;
        }

        await database.Users
            .Where(row => row.Id == token.UserId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.PasswordHash, newPasswordHash),
                cancellationToken);

        await database.SessionFamilies
            .Where(row => row.UserId == token.UserId && row.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.RevokedAt, revokedAt)
                .SetProperty(row => row.RevocationReason, row => row.RevocationReason ?? "password_reset")
                .SetProperty(row => row.Version, row => row.Version + 1),
                cancellationToken);

        await database.Sessions
            .Where(row => row.UserId == token.UserId && row.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.RevokedAt, revokedAt)
                .SetProperty(row => row.Version, row => row.Version + 1),
                cancellationToken);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = audit.AuditId,
            ActorUserId = audit.ActorUserId,
            ActorJob = null,
            EntityType = audit.EntityType,
            EntityRef = audit.EntityRef,
            CorrelationId = audit.CorrelationId,
            AtUtc = audit.OccurredAt,
            Action = audit.Action,
            Reason = "password_reset_confirmed",
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { passwordUpdated = true, sessionsRevoked = true })
        });

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PasswordResetSaveOutcome.Saved;
    }

    private static UserAccountRecord MapUser(UserRow row) =>
        new(
            Id: row.Id,
            Name: row.Name,
            Email: EmailAddress.Parse(row.NormalizedEmail),
            Phone: PhoneNumber.Parse(row.NormalizedPhone),
            PasswordHash: row.PasswordHash,
            Role: Enum.Parse<AccountRole>(row.Role),
            KycTier: Enum.Parse<KycTier>(row.KycLevel),
            Status: Enum.Parse<AccountStatus>(row.Status));
}
