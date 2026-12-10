using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.BillerIntegration;

public sealed class PostgresBillerCallbackInbox(PayLinkDbContext database, TimeProvider clock) : IBillerCallbackInbox
{
    public async Task<BillerCallbackReceipt> RecordAsync(BillerCallbackEvidence evidence, CancellationToken cancellationToken)
    {
        var serialized = JsonSerializer.Serialize(evidence);
        var original = new CallbackInboxRow
        {
            BillerCode = evidence.BillerCode,
            EventId = evidence.EventId,
            Evidence = serialized,
            ReceivedAt = clock.GetUtcNow()
        };
        database.CallbackInbox.Add(original);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return BillerCallbackReceipt.Received;
        }
        catch (DbUpdateException exception) when (IsDuplicate(exception))
        {
            database.Entry(original).State = EntityState.Detached;
        }

        var saved = await database.CallbackInbox.AsNoTracking().SingleAsync(row =>
            row.BillerCode == evidence.BillerCode && row.EventId == evidence.EventId, cancellationToken);
        if (JsonSerializer.Deserialize<BillerCallbackEvidence>(saved.Evidence) == evidence)
        {
            return BillerCallbackReceipt.Duplicate;
        }

        var conflict = new CallbackConflictRow
        {
            BillerCode = evidence.BillerCode,
            EventId = evidence.EventId,
            Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serialized))),
            Evidence = serialized,
            ReceivedAt = clock.GetUtcNow()
        };
        database.CallbackConflicts.Add(conflict);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsDuplicate(exception))
        {
            database.Entry(conflict).State = EntityState.Detached;
        }

        return BillerCallbackReceipt.Conflict;
    }

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
