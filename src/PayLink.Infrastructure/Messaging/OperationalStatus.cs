using Microsoft.EntityFrameworkCore;
using PayLink.Infrastructure.Persistence;
using RabbitMQ.Client;

namespace PayLink.Infrastructure.Messaging;

public sealed record Backlog(int Unpublished, int LateOutbox, int Undelivered, int LateDeliveries, int OverdueBatches);
public sealed record OperationalStatus(Backlog Backlog, string Broker, long? Queued, long? DeadLetters)
{
    public bool Degraded => Broker == "Unavailable" || DeadLetters > 0 || Backlog.LateOutbox > 0 ||
        Backlog.Undelivered > 0 || Backlog.LateDeliveries > 0 || Backlog.OverdueBatches > 0;
}

public sealed class OperationsReader(PayLinkDbContext db, RabbitMqConnectionProvider connections, RabbitMqOptions options, TimeProvider clock)
{
    public async Task<OperationalStatus> ReadAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var late = now.AddMinutes(-3);
        var counts = await db.Database.SqlQuery<Backlog>($"""
            SELECT
              (SELECT count(*)::int FROM outbox_messages WHERE "PublishedAt" IS NULL) AS "Unpublished",
              (SELECT count(*)::int FROM outbox_messages WHERE "PublishedAt" IS NULL AND "OccurredAt"<{late}) AS "LateOutbox",
              (SELECT count(*)::int FROM notification_deliveries WHERE "Status"='Undelivered') AS "Undelivered",
              (SELECT count(*)::int FROM notification_deliveries WHERE "Status" IN ('Pending','Retrying','Sending') AND "UpdatedAt"<{late}) AS "LateDeliveries",
              (SELECT count(DISTINCT b.batch_id)::int FROM netco_batches b JOIN netco_members m USING(batch_id)
                JOIN payments p ON p."Id"=m.payment_id WHERE b.due<={now} AND p."State" IN ('SentToBiller','Unknown')) AS "OverdueBatches"
            """).SingleAsync(ct);
        if (!options.Enabled) return new(counts, "Disabled", null, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var token = timeout.Token;
            var connection = await connections.GetConnectionAsync(token);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
            async Task<long> Depth(string queue) => await channel.MessageCountAsync(queue, token);
            var queued = await Depth(options.NotificationQueueName) + await Depth(options.ReconciliationQueueName)
                + await Depth(options.NotificationRetryQueueName) + await Depth(options.ReconciliationRetryQueueName);
            var dead = await Depth(options.NotificationDeadLetterQueueName) + await Depth(options.ReconciliationDeadLetterQueueName);
            return new(counts, "Available", queued, dead);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(counts, "Unavailable", null, null);
        }
    }
}
