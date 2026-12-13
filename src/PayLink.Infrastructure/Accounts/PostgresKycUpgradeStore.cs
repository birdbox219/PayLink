using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresKycUpgradeStore(PayLinkDbContext database) : IKycUpgradeStore
{
    public async Task<CustomerKycState?> GetCustomerKycStateAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var latest = await database.KycRequests.AsNoTracking()
            .Where(row => row.SubjectId == userId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return new CustomerKycState(
            UserId: user.Id,
            KycTier: Enum.Parse<KycTier>(user.KycLevel),
            AccountStatus: Enum.Parse<AccountStatus>(user.Status),
            LatestRequest: latest is null ? null : MapRequest(latest));
    }

    public async Task<KycRequestCreationOutcome> CreateRequestAsync(
        KycUpgradeRequest request,
        CancellationToken cancellationToken)
    {
        var row = new KycRequestRow
        {
            Id = request.Id,
            SubjectId = request.SubjectUserId,
            ReviewerId = request.ReviewerUserId,
            EvidenceRef = request.EvidenceReference,
            Decision = request.Decision.ToString(),
            Reason = request.Reason,
            CreatedAt = request.CreatedAt,
            ReviewedAt = request.ReviewedAt,
            Version = 1
        };

        database.KycRequests.Add(row);

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return KycRequestCreationOutcome.Created;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.Entry(row).State = EntityState.Detached;
            return KycRequestCreationOutcome.PendingAlreadyExists;
        }
    }

    public async Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken)
    {
        var pendingStatus = KycDecisionStatus.Pending.ToString();

        var rows = await (
            from request in database.KycRequests.AsNoTracking()
            join user in database.Users.AsNoTracking() on request.SubjectId equals user.Id
            where request.Decision == pendingStatus
            orderby request.CreatedAt, request.Id
            select new
            {
                request.Id,
                request.SubjectId,
                user.Name,
                user.KycLevel,
                request.EvidenceRef,
                request.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return rows.Select(row => new PendingKycRequestItem(
            Id: row.Id,
            SubjectUserId: row.SubjectId,
            SubjectName: row.Name,
            CurrentKycTier: Enum.Parse<KycTier>(row.KycLevel),
            EvidenceReference: row.EvidenceRef,
            Decision: KycDecisionStatus.Pending,
            CreatedAt: row.CreatedAt)).ToArray();
    }

    public async Task<KycRequestDecisionTarget?> FindRequestByIdAsync(Guid requestId, CancellationToken cancellationToken)
    {
        var row = await database.KycRequests
            .SingleOrDefaultAsync(item => item.Id == requestId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var subjectTierRaw = await database.Users.AsNoTracking()
            .Where(user => user.Id == row.SubjectId)
            .Select(user => user.KycLevel)
            .SingleAsync(cancellationToken);

        return new KycRequestDecisionTarget(
            Request: MapRequest(row),
            SubjectCurrentTier: Enum.Parse<KycTier>(subjectTierRaw));
    }

    public async Task<KycDecisionSaveOutcome> SaveDecisionAsync(
        KycUpgradeRequest request,
        KycTier resultingTier,
        KycAuditEntry audit,
        CancellationToken cancellationToken)
    {
        var row = database.KycRequests.Local.SingleOrDefault(item => item.Id == request.Id)
            ?? await database.KycRequests.SingleOrDefaultAsync(item => item.Id == request.Id, cancellationToken);

        if (row is null)
        {
            return KycDecisionSaveOutcome.ConcurrencyConflict;
        }

        row.Decision = request.Decision.ToString();
        row.ReviewerId = request.ReviewerUserId;
        row.Reason = request.Reason;
        row.ReviewedAt = request.ReviewedAt;
        row.Version++;

        if (request.Decision == KycDecisionStatus.Approved)
        {
            var userRow = await database.Users.SingleAsync(user => user.Id == request.SubjectUserId, cancellationToken);
            userRow.KycLevel = resultingTier.ToString();
        }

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
            Reason = audit.Reason,
            MaskedBefore = JsonSerializer.Serialize(new { kycTier = audit.PreviousTier.ToString() }),
            MaskedAfter = JsonSerializer.Serialize(new { kycTier = audit.NewTier.ToString() })
        });

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return KycDecisionSaveOutcome.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            database.ChangeTracker.Clear();
            return KycDecisionSaveOutcome.ConcurrencyConflict;
        }
    }

    private static KycUpgradeRequest MapRequest(KycRequestRow row) =>
        new(
            id: row.Id,
            subjectUserId: row.SubjectId,
            reviewerUserId: row.ReviewerId,
            evidenceReference: row.EvidenceRef,
            decision: Enum.Parse<KycDecisionStatus>(row.Decision),
            reason: row.Reason,
            createdAt: row.CreatedAt,
            reviewedAt: row.ReviewedAt);
}
