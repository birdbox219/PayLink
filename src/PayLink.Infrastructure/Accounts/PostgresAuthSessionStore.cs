using Microsoft.EntityFrameworkCore;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresAuthSessionStore(PayLinkDbContext database) : IAuthSessionStore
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

    public async Task CreateSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
    {
        var familyRow = new SessionFamilyRow
        {
            Id = family.Id,
            UserId = family.UserId,
            CreatedAt = family.CreatedAt,
            RevokedAt = family.RevokedAt,
            RevocationReason = family.RevocationReason,
            Version = 1
        };

        database.SessionFamilies.Add(familyRow);
        foreach (var session in family.Sessions)
        {
            database.Sessions.Add(new SessionRow
            {
                Id = session.Id,
                FamilyId = session.FamilyId,
                UserId = session.UserId,
                RefreshHash = session.RefreshTokenHash,
                CreatedAt = session.CreatedAt,
                ExpiresAt = session.ExpiresAt,
                RetiredAt = session.RetiredAt,
                RevokedAt = session.RevokedAt,
                ReplacedBySessionId = session.ReplacedBySessionId,
                Version = 1
            });
        }

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<SessionFamilyLookup?> FindSessionFamilyByRefreshHashAsync(
        string refreshTokenHash,
        CancellationToken cancellationToken)
    {
        var matched = await database.Sessions.AsNoTracking()
            .Where(session => session.RefreshHash == refreshTokenHash)
            .Select(session => new { session.Id, session.FamilyId })
            .SingleOrDefaultAsync(cancellationToken);

        if (matched is null)
        {
            return null;
        }

        return await LoadFamilyAsync(matched.FamilyId, matched.Id, cancellationToken);
    }

    public Task<SessionFamilyLookup?> FindSessionFamilyByIdAsync(
        Guid familyId,
        CancellationToken cancellationToken) =>
        LoadFamilyAsync(familyId, Guid.Empty, cancellationToken);

    public async Task<SessionSaveOutcome> SaveSessionFamilyAsync(
        SessionFamily family,
        CancellationToken cancellationToken)
    {
        var familyRow = database.SessionFamilies.Local.SingleOrDefault(row => row.Id == family.Id)
            ?? await database.SessionFamilies.SingleOrDefaultAsync(row => row.Id == family.Id, cancellationToken);

        if (familyRow is null)
        {
            return SessionSaveOutcome.ConcurrencyConflict;
        }

        if (familyRow.RevokedAt != family.RevokedAt || familyRow.RevocationReason != family.RevocationReason)
        {
            familyRow.RevokedAt = family.RevokedAt;
            familyRow.RevocationReason = family.RevocationReason;
            familyRow.Version++;
        }

        var existingRows = database.Sessions.Local
            .Where(row => row.FamilyId == family.Id)
            .ToDictionary(row => row.Id);

        foreach (var session in family.Sessions)
        {
            if (existingRows.TryGetValue(session.Id, out var row))
            {
                if (row.RetiredAt != session.RetiredAt
                    || row.RevokedAt != session.RevokedAt
                    || row.ReplacedBySessionId != session.ReplacedBySessionId)
                {
                    row.RetiredAt = session.RetiredAt;
                    row.RevokedAt = session.RevokedAt;
                    row.ReplacedBySessionId = session.ReplacedBySessionId;
                    row.Version++;
                }
            }
            else
            {
                database.Sessions.Add(new SessionRow
                {
                    Id = session.Id,
                    FamilyId = session.FamilyId,
                    UserId = session.UserId,
                    RefreshHash = session.RefreshTokenHash,
                    CreatedAt = session.CreatedAt,
                    ExpiresAt = session.ExpiresAt,
                    RetiredAt = session.RetiredAt,
                    RevokedAt = session.RevokedAt,
                    ReplacedBySessionId = session.ReplacedBySessionId,
                    Version = 1
                });
            }
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return SessionSaveOutcome.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            database.ChangeTracker.Clear();
            return SessionSaveOutcome.ConcurrencyConflict;
        }
    }

    private async Task<SessionFamilyLookup?> LoadFamilyAsync(
        Guid familyId,
        Guid matchedSessionId,
        CancellationToken cancellationToken)
    {
        var familyRow = await database.SessionFamilies
            .SingleOrDefaultAsync(row => row.Id == familyId, cancellationToken);
        if (familyRow is null)
        {
            return null;
        }

        var userRow = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(user => user.Id == familyRow.UserId, cancellationToken);
        if (userRow is null)
        {
            return null;
        }

        var sessionRows = await database.Sessions
            .Where(session => session.FamilyId == familyId)
            .OrderBy(session => session.CreatedAt)
            .ToListAsync(cancellationToken);

        var family = new SessionFamily(
            id: familyRow.Id,
            userId: familyRow.UserId,
            createdAt: familyRow.CreatedAt,
            revokedAt: familyRow.RevokedAt,
            revocationReason: familyRow.RevocationReason,
            sessions: sessionRows.Select(row => new RefreshSession(
                id: row.Id,
                familyId: row.FamilyId,
                userId: row.UserId,
                refreshTokenHash: row.RefreshHash,
                createdAt: row.CreatedAt,
                expiresAt: row.ExpiresAt,
                retiredAt: row.RetiredAt,
                revokedAt: row.RevokedAt,
                replacedBySessionId: row.ReplacedBySessionId)));

        return new SessionFamilyLookup(family, matchedSessionId, MapUser(userRow));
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
