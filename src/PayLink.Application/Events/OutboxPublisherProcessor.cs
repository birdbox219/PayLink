namespace PayLink.Application.Events;

public sealed record OutboxPublishBatchResult(int Claimed, int Published, int Failed);

public sealed class OutboxPublisherProcessor(
    IOutboxStore store,
    IEventPublisher publisher,
    TimeProvider clock,
    TimeSpan? leaseDuration = null,
    TimeSpan? baseRetryDelay = null,
    TimeSpan? maxRetryDelay = null)
{
    private readonly TimeSpan lease = leaseDuration ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan initialBackoff = baseRetryDelay ?? TimeSpan.FromSeconds(2);
    private readonly TimeSpan maxBackoff = maxRetryDelay ?? TimeSpan.FromSeconds(60);

    public async Task<OutboxPublishBatchResult> PublishPendingBatchAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        if (batchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be at least 1.");
        }

        var now = clock.GetUtcNow();
        var batch = await store.ClaimBatchAsync(batchSize, now, lease, cancellationToken);
        if (batch.Count == 0)
        {
            return new OutboxPublishBatchResult(0, 0, 0);
        }

        var published = 0;
        var failed = 0;

        foreach (var message in batch)
        {
            try
            {
                await publisher.PublishAsync(message.ToEnvelope(), cancellationToken);
                await store.MarkPublishedAsync(message.EventId, clock.GetUtcNow(), cancellationToken);
                published++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                var attemptedAt = clock.GetUtcNow();
                var delay = CalculateBackoff(message.PublishAttempts);
                await store.RecordPublishFailureAsync(
                    message.EventId,
                    attemptedAt,
                    attemptedAt.Add(delay),
                    TruncateError(exception),
                    cancellationToken);
            }
        }

        return new OutboxPublishBatchResult(batch.Count, published, failed);
    }

    private TimeSpan CalculateBackoff(int currentAttempts)
    {
        var exponent = Math.Clamp(currentAttempts, 0, 10);
        var seconds = initialBackoff.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, maxBackoff.TotalSeconds));
    }

    private static string TruncateError(Exception exception)
    {
        var summary = $"{exception.GetType().Name}: {exception.Message}";
        return summary.Length <= 512 ? summary : summary[..512];
    }
}
