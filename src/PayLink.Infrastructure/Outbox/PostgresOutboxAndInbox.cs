using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Events;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Outbox;

public sealed class PostgresOutboxStore(PayLinkDbContext database) : IOutboxWriter, IOutboxStore
{
    public void Stage(IntegrationEventEnvelope integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        database.OutboxMessages.Add(ToRow(integrationEvent));
    }

    public async Task EnqueueAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken)
    {
        Stage(integrationEvent);
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxMessageRecord>> ClaimBatchAsync(
        int batchSize,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var leaseUntil = nowUtc.Add(leaseDuration);

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var rows = await database.OutboxMessages
            .FromSqlInterpolated($"""
                SELECT * FROM outbox_messages
                WHERE "PublishedAt" IS NULL
                  AND ("LeaseUntil" IS NULL OR "LeaseUntil" <= {nowUtc})
                  AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {nowUtc})
                ORDER BY "OccurredAt"
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }

        foreach (var row in rows)
        {
            row.LeaseUntil = leaseUntil;
        }

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        foreach (var row in rows)
        {
            database.Entry(row).State = EntityState.Detached;
        }

        return rows.Select(ToRecord).ToArray();
    }

    public async Task MarkPublishedAsync(Guid eventId, DateTimeOffset publishedAtUtc, CancellationToken cancellationToken)
    {
        await database.OutboxMessages
            .Where(row => row.EventId == eventId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.PublishedAt, publishedAtUtc)
                .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
                .SetProperty(row => row.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(row => row.LastError, (string?)null),
                cancellationToken);
    }

    public async Task RecordPublishFailureAsync(
        Guid eventId,
        DateTimeOffset attemptedAtUtc,
        DateTimeOffset nextRetryAtUtc,
        string error,
        CancellationToken cancellationToken)
    {
        await database.OutboxMessages
            .Where(row => row.EventId == eventId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
                .SetProperty(row => row.NextAttemptAt, nextRetryAtUtc)
                .SetProperty(row => row.PublishAttempts, row => row.PublishAttempts + 1)
                .SetProperty(row => row.LastError, error),
                cancellationToken);
    }

    private static OutboxMessageRow ToRow(IntegrationEventEnvelope envelope) =>
        new()
        {
            EventId = envelope.EventId,
            Type = envelope.Type,
            Version = envelope.Version,
            ResourceType = envelope.ResourceType,
            ResourceRef = envelope.ResourceRef,
            CorrelationId = envelope.CorrelationId,
            Payload = envelope.PayloadJson,
            OccurredAt = envelope.OccurredAtUtc,
            LeaseUntil = null,
            PublishedAt = null,
            NextAttemptAt = null,
            PublishAttempts = 0,
            LastError = null
        };

    private static OutboxMessageRecord ToRecord(OutboxMessageRow row) =>
        new(
            row.EventId,
            row.Type,
            row.Version,
            row.ResourceType,
            row.ResourceRef,
            row.CorrelationId,
            row.Payload,
            row.OccurredAt,
            row.LeaseUntil,
            row.PublishedAt,
            row.PublishAttempts);
}

public sealed class PostgresConsumerInbox(PayLinkDbContext database) : IConsumerInbox
{
    public Task<bool> HasHandledAsync(Guid eventId, string consumerName, CancellationToken cancellationToken) =>
        database.ConsumerInbox
            .AsNoTracking()
            .AnyAsync(row => row.EventId == eventId && row.Consumer == consumerName, cancellationToken);

    public async Task MarkHandledAsync(
        Guid eventId,
        string consumerName,
        DateTimeOffset handledAtUtc,
        CancellationToken cancellationToken)
    {
        var row = new ConsumerInboxRow
        {
            EventId = eventId,
            Consumer = consumerName,
            HandledAt = handledAtUtc
        };

        database.ConsumerInbox.Add(row);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            database.Entry(row).State = EntityState.Detached;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.Entry(row).State = EntityState.Detached;
        }
    }
}
