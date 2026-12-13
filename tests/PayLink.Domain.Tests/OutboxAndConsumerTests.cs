using System.Text;
using System.Text.Json;
using PayLink.Application.Events;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class OutboxAndConsumerTests
{
    private readonly MutableClock clock = new(new DateTimeOffset(2026, 12, 13, 16, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task OutboxPublisherClaimsPublishesAndMarksPublishedOnlyAfterBrokerConfirmation()
    {
        var store = new InMemoryOutboxStore();
        var publisher = new StubEventPublisher();
        var processor = new OutboxPublisherProcessor(store, publisher, clock);

        var envelope = CompletedEnvelope("PL-OUTBOX-1");
        await store.EnqueueAsync(envelope, CancellationToken.None);

        var result = await processor.PublishPendingBatchAsync(10, CancellationToken.None);

        Assert.Equal(1, result.Claimed);
        Assert.Equal(1, result.Published);
        Assert.Equal(0, result.Failed);
        Assert.Single(publisher.PublishedEvents);
        Assert.NotNull(store.Get(envelope.EventId).PublishedAtUtc);
        Assert.Null(store.Get(envelope.EventId).LeaseUntilUtc);
    }

    [Fact]
    public async Task BrokerUnavailableRetriesWithBackoffWithoutLosingEvent()
    {
        var store = new InMemoryOutboxStore();
        var publisher = new StubEventPublisher { FailNext = 2 };
        var processor = new OutboxPublisherProcessor(
            store,
            publisher,
            clock,
            leaseDuration: TimeSpan.FromSeconds(30),
            baseRetryDelay: TimeSpan.FromSeconds(2),
            maxRetryDelay: TimeSpan.FromSeconds(60));

        var envelope = CompletedEnvelope("PL-OUTBOX-RETRY");
        await store.EnqueueAsync(envelope, CancellationToken.None);

        // Attempt 1 fails -> backoff 2s
        var first = await processor.PublishPendingBatchAsync(10, CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(1, 0, 1), first);
        var recordAfterFirst = store.Get(envelope.EventId);
        Assert.Null(recordAfterFirst.PublishedAtUtc);
        Assert.Null(recordAfterFirst.LeaseUntilUtc);
        Assert.Equal(1, recordAfterFirst.PublishAttempts);
        Assert.Equal(clock.GetUtcNow().AddSeconds(2), recordAfterFirst.NextAttemptAtUtc);

        // Not due yet at +1s
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new OutboxPublishBatchResult(0, 0, 0),
            await processor.PublishPendingBatchAsync(10, CancellationToken.None));

        // Due at +2s -> fails again -> backoff 4s
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = await processor.PublishPendingBatchAsync(10, CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(1, 0, 1), second);
        Assert.Equal(2, store.Get(envelope.EventId).PublishAttempts);

        // Broker recovers after +4s -> publishes once
        clock.Advance(TimeSpan.FromSeconds(4));
        var third = await processor.PublishPendingBatchAsync(10, CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(1, 1, 0), third);
        Assert.Single(publisher.PublishedEvents);
        Assert.NotNull(store.Get(envelope.EventId).PublishedAtUtc);
    }

    [Fact]
    public async Task PublisherCrashAfterBrokerConfirmCausesDuplicatePublishButConsumerDeduplicatesViaInbox()
    {
        var store = new InMemoryOutboxStore { FailMarkPublishedOnce = true };
        var publisher = new StubEventPublisher();
        var processor = new OutboxPublisherProcessor(store, publisher, clock, leaseDuration: TimeSpan.FromSeconds(10));

        var envelope = CompletedEnvelope("PL-CRASH-DUP");
        await store.EnqueueAsync(envelope, CancellationToken.None);

        // Publisher sends to broker, then fails before MarkPublishedAsync commits
        var firstBatch = await processor.PublishPendingBatchAsync(10, CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(1, 0, 1), firstBatch);

        Assert.Single(publisher.PublishedEvents);
        Assert.Null(store.Get(envelope.EventId).PublishedAtUtc);

        // Lease / backoff expires; restarted publisher republishes the same EventId
        clock.Advance(TimeSpan.FromSeconds(11));
        var recovered = await processor.PublishPendingBatchAsync(10, CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(1, 1, 0), recovered);
        Assert.Equal(2, publisher.PublishedEvents.Count);

        // Consumer receives both publications and sends notifications only once
        var inbox = new InMemoryConsumerInbox();
        var notifications = new RecordingNotificationService();
        var consumer = new PaymentOutcomeEventConsumer(inbox, notifications, clock);

        var firstBytes = Serialize(publisher.PublishedEvents[0]);
        var duplicateBytes = Serialize(publisher.PublishedEvents[1]);

        var firstDecision = await consumer.HandleAsync(firstBytes, 0, CancellationToken.None);
        var secondDecision = await consumer.HandleAsync(duplicateBytes, 0, CancellationToken.None);

        Assert.Equal(EventConsumeOutcome.Ack, firstDecision.Outcome);
        Assert.False(firstDecision.Deduplicated);
        Assert.Equal(EventConsumeOutcome.Ack, secondDecision.Outcome);
        Assert.True(secondDecision.Deduplicated);
        Assert.Single(notifications.Received);
        Assert.True(await inbox.HasHandledAsync(envelope.EventId, PaymentOutcomeEventConsumer.ConsumerName, CancellationToken.None));
    }

    [Fact]
    public async Task MalformedAndUnsupportedVersionEventsRouteDirectlyToDeadLetter()
    {
        var inbox = new InMemoryConsumerInbox();
        var notifications = new RecordingNotificationService();
        var consumer = new PaymentOutcomeEventConsumer(inbox, notifications, clock);

        var malformed = await consumer.HandleAsync("{not-json"u8.ToArray(), 0, CancellationToken.None);
        Assert.Equal(EventConsumeOutcome.DeadLetter, malformed.Outcome);
        Assert.Equal("malformed_envelope", malformed.Reason);

        var unsupported = CompletedEnvelope("PL-V99") with { Version = 99 };
        var unsupportedDecision = await consumer.HandleAsync(Serialize(unsupported), 0, CancellationToken.None);
        Assert.Equal(EventConsumeOutcome.DeadLetter, unsupportedDecision.Outcome);
        Assert.Equal("unsupported_version:99", unsupportedDecision.Reason);

        var badPayloadEnvelope = CompletedEnvelope("PL-BAD-PAYLOAD") with { PayloadJson = "{bad" };
        var badPayloadDecision = await consumer.HandleAsync(Serialize(badPayloadEnvelope), 0, CancellationToken.None);
        Assert.Equal(EventConsumeOutcome.DeadLetter, badPayloadDecision.Outcome);
        Assert.Equal("malformed_payload", badPayloadDecision.Reason);

        Assert.Empty(notifications.Received);
    }

    [Fact]
    public async Task TransientFailureRetriesUntilExhaustedThenDeadLettersAndRestartRecoversUnacked()
    {
        var inbox = new InMemoryConsumerInbox();
        var notifications = new RecordingNotificationService { ThrowTransient = true };
        var consumer = new PaymentOutcomeEventConsumer(inbox, notifications, clock, maxConsumerRetries: 3);

        var bytes = Serialize(FailedEnvelope("PL-FAIL-RETRY"));

        Assert.Equal(EventConsumeOutcome.Retry, (await consumer.HandleAsync(bytes, 0, CancellationToken.None)).Outcome);
        Assert.Equal(EventConsumeOutcome.Retry, (await consumer.HandleAsync(bytes, 1, CancellationToken.None)).Outcome);
        Assert.Equal(EventConsumeOutcome.Retry, (await consumer.HandleAsync(bytes, 2, CancellationToken.None)).Outcome);

        var exhausted = await consumer.HandleAsync(bytes, 3, CancellationToken.None);
        Assert.Equal(EventConsumeOutcome.DeadLetter, exhausted.Outcome);
        Assert.StartsWith("retry_exhausted:", exhausted.Reason);

        // Simulate restart / recovery before retry exhaustion: not in inbox yet, so restarted consumer processes it
        notifications.ThrowTransient = false;
        var restarted = await consumer.HandleAsync(bytes, 1, CancellationToken.None);
        Assert.Equal(EventConsumeOutcome.Ack, restarted.Outcome);
        Assert.Single(notifications.Received);
        Assert.Equal(NotificationOutcomeKind.Refused, notifications.Received[0].Outcome);
    }

    [Fact]
    public async Task ConcurrentClaimPreventsTwoPublishersFromClaimingSameUnpublishedEvent()
    {
        var store = new InMemoryOutboxStore();
        var envelope = CompletedEnvelope("PL-CONCURRENT");
        await store.EnqueueAsync(envelope, CancellationToken.None);

        var claimA = await store.ClaimBatchAsync(10, clock.GetUtcNow(), TimeSpan.FromSeconds(30), CancellationToken.None);
        var claimB = await store.ClaimBatchAsync(10, clock.GetUtcNow(), TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Single(claimA);
        Assert.Empty(claimB);
    }

    private IntegrationEventEnvelope CompletedEnvelope(string paymentRef) =>
        OutboxEventFactory.CreateCompleted(
            Guid.NewGuid(),
            $"corr-{paymentRef}",
            new PaymentCompletedEvent(
                Guid.NewGuid(),
                paymentRef,
                "ElectroCo Electricity",
                350.00m,
                2.50m,
                352.50m,
                "EGP",
                "Completed",
                clock.GetUtcNow(),
                Guid.NewGuid(),
                SmsDestination: "+201001234567"),
            clock.GetUtcNow());

    private IntegrationEventEnvelope FailedEnvelope(string paymentRef) =>
        OutboxEventFactory.CreateFailed(
            Guid.NewGuid(),
            $"corr-{paymentRef}",
            new PaymentFailedEvent(
                Guid.NewGuid(),
                paymentRef,
                "AquaCo Water",
                125.00m,
                2.50m,
                127.50m,
                "EGP",
                "Refunded",
                clock.GetUtcNow(),
                Guid.NewGuid(),
                SmsDestination: "+201001234567",
                RefusalReason: "overpayment"),
            clock.GetUtcNow());

    private static byte[] Serialize(IntegrationEventEnvelope envelope) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonSerializerOptions.Web));

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private sealed class StubEventPublisher : IEventPublisher
    {
        public int FailNext { get; set; }
        public List<IntegrationEventEnvelope> PublishedEvents { get; } = [];

        public Task PublishAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken)
        {
            if (FailNext > 0)
            {
                FailNext--;
                throw new TimeoutException("Broker unavailable.");
            }

            PublishedEvents.Add(integrationEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryOutboxStore : IOutboxWriter, IOutboxStore
    {
        private readonly Dictionary<Guid, MutableOutboxItem> rows = [];
        public bool FailMarkPublishedOnce { get; set; }

        public void Stage(IntegrationEventEnvelope integrationEvent) =>
            rows[integrationEvent.EventId] = new MutableOutboxItem(integrationEvent);

        public Task EnqueueAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken)
        {
            Stage(integrationEvent);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OutboxMessageRecord>> ClaimBatchAsync(
            int batchSize,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            var claimed = rows.Values
                .Where(r => r.PublishedAtUtc is null
                    && (r.LeaseUntilUtc is null || r.LeaseUntilUtc <= nowUtc)
                    && (r.NextAttemptAtUtc is null || r.NextAttemptAtUtc <= nowUtc))
                .OrderBy(r => r.Envelope.OccurredAtUtc)
                .Take(batchSize)
                .ToArray();

            foreach (var item in claimed)
            {
                item.LeaseUntilUtc = nowUtc.Add(leaseDuration);
            }

            IReadOnlyList<OutboxMessageRecord> records = claimed
                .Select(item => item.ToRecord())
                .ToArray();
            return Task.FromResult(records);
        }

        public Task MarkPublishedAsync(Guid eventId, DateTimeOffset publishedAtUtc, CancellationToken cancellationToken)
        {
            if (FailMarkPublishedOnce)
            {
                FailMarkPublishedOnce = false;
                throw new InvalidOperationException("Simulated publisher crash before marking published.");
            }

            var item = rows[eventId];
            item.PublishedAtUtc = publishedAtUtc;
            item.LeaseUntilUtc = null;
            item.NextAttemptAtUtc = null;
            return Task.CompletedTask;
        }

        public Task RecordPublishFailureAsync(
            Guid eventId,
            DateTimeOffset attemptedAtUtc,
            DateTimeOffset nextRetryAtUtc,
            string error,
            CancellationToken cancellationToken)
        {
            var item = rows[eventId];
            item.LeaseUntilUtc = null;
            item.NextAttemptAtUtc = nextRetryAtUtc;
            item.PublishAttempts++;
            return Task.CompletedTask;
        }

        public MutableOutboxItem Get(Guid eventId) => rows[eventId];

        public sealed class MutableOutboxItem(IntegrationEventEnvelope envelope)
        {
            public IntegrationEventEnvelope Envelope { get; } = envelope;
            public DateTimeOffset? LeaseUntilUtc { get; set; }
            public DateTimeOffset? PublishedAtUtc { get; set; }
            public DateTimeOffset? NextAttemptAtUtc { get; set; }
            public int PublishAttempts { get; set; }

            public OutboxMessageRecord ToRecord() =>
                new(
                    Envelope.EventId,
                    Envelope.Type,
                    Envelope.Version,
                    Envelope.ResourceType,
                    Envelope.ResourceRef,
                    Envelope.CorrelationId,
                    Envelope.PayloadJson,
                    Envelope.OccurredAtUtc,
                    LeaseUntilUtc,
                    PublishedAtUtc,
                    PublishAttempts);
        }
    }

    private sealed class InMemoryConsumerInbox : IConsumerInbox
    {
        private readonly HashSet<(Guid EventId, string Consumer)> handled = [];

        public Task<bool> HasHandledAsync(Guid eventId, string consumerName, CancellationToken cancellationToken) =>
            Task.FromResult(handled.Contains((eventId, consumerName)));

        public Task MarkHandledAsync(Guid eventId, string consumerName, DateTimeOffset handledAtUtc, CancellationToken cancellationToken)
        {
            handled.Add((eventId, consumerName));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public bool ThrowTransient { get; set; }
        public List<PaymentOutcomeNotification> Received { get; } = [];

        public Task<NotificationProcessResult> NotifyPaymentOutcomeAsync(
            PaymentOutcomeNotification notification,
            CancellationToken cancellationToken)
        {
            if (ThrowTransient)
            {
                throw new InvalidOperationException("Database temporarily unavailable.");
            }

            Received.Add(notification);
            return Task.FromResult(new NotificationProcessResult(notification.EventId, notification.PaymentReference, []));
        }

        public Task<int> ProcessDueDeliveriesAsync(int batchSize, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<NotificationDeliveryView>> GetDeliveriesByPaymentAsync(
            Guid paymentId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NotificationDeliveryView>>([]);
    }
}
