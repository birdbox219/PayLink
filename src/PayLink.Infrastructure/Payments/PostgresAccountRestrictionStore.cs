using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Domain.FraudChecks;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresAccountRestrictionStore(
    PayLinkDbContext database,
    TimeProvider clock) : IAccountRestrictionStore
{
    public async Task<IReadOnlyList<AccountRestrictionView>> ListActiveAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        return await database.AccountRestrictions.AsNoTracking()
            .Where(row => row.UserId == userId && row.RevokedAtUtc == null && (row.ExpiresAtUtc == null || now < row.ExpiresAtUtc))
            .OrderByDescending(row => row.CreatedAtUtc)
            .Select(row => new AccountRestrictionView(
                row.Id,
                row.UserId,
                row.Kind,
                row.Reason,
                row.CreatedAtUtc,
                row.ExpiresAtUtc))
            .ToListAsync(cancellationToken);
    }

    public async Task<AccountRestrictionView?> BlockAsync(
        Guid userId,
        Guid supportActorId,
        string reason,
        DateTimeOffset? expiresAtUtc,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var userExists = await database.Users.AsNoTracking().AnyAsync(u => u.Id == userId, cancellationToken);
        if (!userExists)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var row = new AccountRestrictionRow
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Kind = AccountRestrictionKind.ManualBlock.ToString(),
            Reason = reason.Trim(),
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            CreatedByActorId = supportActorId
        };

        database.AccountRestrictions.Add(row);
        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = supportActorId,
            ActorJob = null,
            EntityType = "UserAccount",
            EntityRef = userId.ToString("D"),
            CorrelationId = correlationId,
            AtUtc = now,
            Action = "account_blocked",
            Reason = row.Reason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { kind = row.Kind, expiresAtUtc = row.ExpiresAtUtc })
        });

        await database.SaveChangesAsync(cancellationToken);

        return new AccountRestrictionView(
            row.Id,
            row.UserId,
            row.Kind,
            row.Reason,
            row.CreatedAtUtc,
            row.ExpiresAtUtc);
    }

    public async Task<int?> UnblockManualAsync(
        Guid userId,
        Guid supportActorId,
        string reason,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var userExists = await database.Users.AsNoTracking().AnyAsync(u => u.Id == userId, cancellationToken);
        if (!userExists)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var manualKind = AccountRestrictionKind.ManualBlock.ToString();
        // Clearing manual blocks never clears an active VelocityBlock (SRS US-21 / AC-15).
        var activeManualBlocks = await database.AccountRestrictions
            .Where(row => row.UserId == userId
                && row.Kind == manualKind
                && row.RevokedAtUtc == null
                && (row.ExpiresAtUtc == null || now < row.ExpiresAtUtc))
            .ToListAsync(cancellationToken);

        foreach (var block in activeManualBlocks)
        {
            block.RevokedAtUtc = now;
        }

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = supportActorId,
            ActorJob = null,
            EntityType = "UserAccount",
            EntityRef = userId.ToString("D"),
            CorrelationId = correlationId,
            AtUtc = now,
            Action = "account_unblocked",
            Reason = reason.Trim(),
            MaskedBefore = JsonSerializer.Serialize(new { revokedManualBlocks = activeManualBlocks.Count }),
            MaskedAfter = JsonSerializer.Serialize(new { manualBlockActive = false })
        });

        await database.SaveChangesAsync(cancellationToken);
        return activeManualBlocks.Count;
    }
}
