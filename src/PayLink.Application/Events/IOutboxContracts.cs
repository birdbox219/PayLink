namespace PayLink.Application.Events;

public sealed record OutboxMessageRecord(
    Guid EventId,
    string Type,
    int Version,
    string ResourceType,
    string ResourceRef,
    string CorrelationId,
    string PayloadJson,
    DateTimeOffset OccurredAtUtc,
    DateTimeOffset? LeaseUntilUtc,
    DateTimeOffset? PublishedAtUtc,
    int PublishAttempts)
{
    public IntegrationEventEnvelope ToEnvelope() =>
        new(EventId, Type, Version, ResourceType, ResourceRef, CorrelationId, OccurredAtUtc, PayloadJson);
}

public interface IOutboxWriter
{
    void Stage(IntegrationEventEnvelope integrationEvent);

    Task EnqueueAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken);
}

public interface IOutboxStore
{
    Task<IReadOnlyList<OutboxMessageRecord>> ClaimBatchAsync(
        int batchSize,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task MarkPublishedAsync(Guid eventId, DateTimeOffset publishedAtUtc, CancellationToken cancellationToken);

    Task RecordPublishFailureAsync(
        Guid eventId,
        DateTimeOffset attemptedAtUtc,
        DateTimeOffset nextRetryAtUtc,
        string error,
        CancellationToken cancellationToken);
}

public interface IEventPublisher
{
    Task PublishAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken);
}

public interface IConsumerInbox
{
    Task<bool> HasHandledAsync(Guid eventId, string consumerName, CancellationToken cancellationToken);

    Task MarkHandledAsync(Guid eventId, string consumerName, DateTimeOffset handledAtUtc, CancellationToken cancellationToken);
}
