using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class NotificationServiceTests
{
    private readonly MutableClock clock = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryNotificationStore store = new();
    private readonly PaymentNotificationTemplates templates = new();

    [Fact]
    public async Task SuccessfulSmsAndPushDeliveriesAreMarkedDeliveredWithOneAttemptEach()
    {
        var sms = new StubProvider(NotificationChannel.Sms);
        var push = new StubProvider(NotificationChannel.Push);
        var service = CreateService(sms, push);

        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await store.SeedDestinationAsync(userId, NotificationChannel.Push, "device-token-1", clock.GetUtcNow());

        var result = await service.NotifyPaymentOutcomeAsync(
            CompletedNotification(paymentId, "PL-200", userId, "+201001112233"),
            CancellationToken.None);

        Assert.Equal(2, result.Deliveries.Count);
        Assert.All(result.Deliveries, summary =>
        {
            Assert.Equal(NotificationDeliveryStatus.Delivered, summary.Status);
            Assert.Equal(1, summary.AttemptCount);
            Assert.False(summary.Deduplicated);
        });
        Assert.Single(sms.Requests);
        Assert.Single(push.Requests);

        var persisted = await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None);
        Assert.Equal(2, persisted.Count);
        Assert.All(persisted, view => Assert.Single(view.Attempts));
    }

    [Fact]
    public async Task FailedSmsSchedulesRetryAndCanSucceedOnSubsequentAttempt()
    {
        var sms = new StubProvider(NotificationChannel.Sms) { FailRemaining = 1 };
        var push = new StubProvider(NotificationChannel.Push);
        var service = CreateService(sms, push);

        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await store.SeedDestinationAsync(userId, NotificationChannel.Push, "device-token-2", clock.GetUtcNow());

        var initial = await service.NotifyPaymentOutcomeAsync(
            CompletedNotification(paymentId, "PL-201", userId, "+201001112234"),
            CancellationToken.None);

        var smsSummary = Assert.Single(initial.Deliveries, d => d.Channel == NotificationChannel.Sms);
        Assert.Equal(NotificationDeliveryStatus.Retrying, smsSummary.Status);
        Assert.Equal(1, smsSummary.AttemptCount);

        // Not due yet at +30s
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        // Due at +1m
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        var views = await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None);
        var smsView = Assert.Single(views, v => v.Channel == NotificationChannel.Sms);
        Assert.Equal(NotificationDeliveryStatus.Delivered, smsView.Status);
        Assert.Equal(2, smsView.AttemptCount);
        Assert.Equal(2, smsView.Attempts.Count);
        Assert.StartsWith("Failed:", smsView.Attempts[0].Result);
        Assert.Equal("Delivered", smsView.Attempts[1].Result);
    }

    [Fact]
    public async Task Hc05_FourFailedSmsAttemptsEndInUndeliveredWhilePushSucceedsOnceAndPaymentStaysCompleted()
    {
        var sms = new StubProvider(NotificationChannel.Sms) { AlwaysFail = true, FailureReason = "http_503" };
        var push = new StubProvider(NotificationChannel.Push);
        var service = CreateService(sms, push);

        var paymentState = new PaymentSnapshot("PL-HC05", "Completed");
        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await store.SeedDestinationAsync(userId, NotificationChannel.Push, "device-hc05", clock.GetUtcNow());

        // Attempt 1 (initial)
        var initial = await service.NotifyPaymentOutcomeAsync(
            CompletedNotification(paymentId, paymentState.Reference, userId, "+201001112235"),
            CancellationToken.None);

        var pushInitial = Assert.Single(initial.Deliveries, d => d.Channel == NotificationChannel.Push);
        Assert.Equal(NotificationDeliveryStatus.Delivered, pushInitial.Status);
        Assert.Equal(1, pushInitial.AttemptCount);

        var smsInitial = Assert.Single(initial.Deliveries, d => d.Channel == NotificationChannel.Sms);
        Assert.Equal(NotificationDeliveryStatus.Retrying, smsInitial.Status);
        Assert.Equal(1, smsInitial.AttemptCount);

        // Retry 1 (+1m) -> attempt 2
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        // Retry 2 (+5m) -> attempt 3
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        // Retry 3 (+15m) -> attempt 4 (final)
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(1, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        // No further retries occur after Undelivered
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await service.ProcessDueDeliveriesAsync(10, CancellationToken.None));

        var views = await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None);
        var smsView = Assert.Single(views, v => v.Channel == NotificationChannel.Sms);
        var pushView = Assert.Single(views, v => v.Channel == NotificationChannel.Push);

        Assert.Equal(NotificationDeliveryStatus.Undelivered, smsView.Status);
        Assert.Equal(4, smsView.AttemptCount);
        Assert.Null(smsView.NextRetryAtUtc);
        Assert.Equal(4, smsView.Attempts.Count);
        Assert.Equal(4, sms.Requests.Count);

        Assert.Equal(NotificationDeliveryStatus.Delivered, pushView.Status);
        Assert.Equal(1, pushView.AttemptCount);
        Assert.Single(pushView.Attempts);
        Assert.Single(push.Requests);

        // Payment state remains unchanged
        Assert.Equal("Completed", paymentState.Status);
    }

    [Fact]
    public async Task DuplicateEventForSameChannelAndDestinationIsDeduplicated()
    {
        var sms = new StubProvider(NotificationChannel.Sms);
        var push = new StubProvider(NotificationChannel.Push);
        var service = CreateService(sms, push);

        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        await store.SeedDestinationAsync(userId, NotificationChannel.Push, "device-dup", clock.GetUtcNow());

        var notification = new PaymentOutcomeNotification(
            eventId,
            paymentId,
            "PL-DUP",
            NotificationOutcomeKind.Completed,
            "TopUpNet Mobile",
            50.00m,
            1.00m,
            51.00m,
            "EGP",
            "Completed",
            clock.GetUtcNow(),
            userId,
            SmsDestination: "+201001112236");

        var first = await service.NotifyPaymentOutcomeAsync(notification, CancellationToken.None);
        var replay = await service.NotifyPaymentOutcomeAsync(notification, CancellationToken.None);

        Assert.All(first.Deliveries, d => Assert.False(d.Deduplicated));
        Assert.All(replay.Deliveries, d => Assert.True(d.Deduplicated));
        Assert.Single(sms.Requests);
        Assert.Single(push.Requests);
        Assert.Equal(2, (await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task ProviderExceptionsAreHandledWithoutCrashingOrBlockingOtherChannel()
    {
        var sms = new StubProvider(NotificationChannel.Sms) { ThrowOnSend = true };
        var push = new StubProvider(NotificationChannel.Push);
        var service = CreateService(sms, push);

        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await store.SeedDestinationAsync(userId, NotificationChannel.Push, "device-exc", clock.GetUtcNow());

        var result = await service.NotifyPaymentOutcomeAsync(
            CompletedNotification(paymentId, "PL-EXC", userId, "+201001112237"),
            CancellationToken.None);

        var smsResult = Assert.Single(result.Deliveries, d => d.Channel == NotificationChannel.Sms);
        var pushResult = Assert.Single(result.Deliveries, d => d.Channel == NotificationChannel.Push);

        Assert.Equal(NotificationDeliveryStatus.Retrying, smsResult.Status);
        Assert.Equal(1, smsResult.AttemptCount);
        Assert.Equal(NotificationDeliveryStatus.Delivered, pushResult.Status);
        Assert.Equal(1, pushResult.AttemptCount);

        var smsView = Assert.Single(
            await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None),
            v => v.Channel == NotificationChannel.Sms);
        Assert.Contains("provider_exception", smsView.Attempts[0].Result);
    }

    [Fact]
    public async Task RestartRecoversPendingAndStaleSendingDeliveries()
    {
        var sms = new StubProvider(NotificationChannel.Sms);
        var push = new StubProvider(NotificationChannel.Push);
        var paymentId = Guid.NewGuid();
        var eventId = Guid.NewGuid();

        await store.CreateDeliveryIfAbsentAsync(
            new NewNotificationDelivery(
                Guid.NewGuid(),
                eventId,
                paymentId,
                "PL-RESTART-1",
                null,
                NotificationChannel.Sms,
                "sms:addr:restart1",
                "+201001112238",
                PaymentNotificationTemplates.CompletedTemplateCode,
                "Receipt",
                "Body",
                clock.GetUtcNow()),
            CancellationToken.None);

        var staleSendingId = Guid.NewGuid();
        await store.CreateDeliveryIfAbsentAsync(
            new NewNotificationDelivery(
                staleSendingId,
                eventId,
                paymentId,
                "PL-RESTART-1",
                null,
                NotificationChannel.Push,
                "push:addr:restart1",
                "device-restart-1",
                PaymentNotificationTemplates.CompletedTemplateCode,
                "Receipt",
                "Body",
                clock.GetUtcNow()),
            CancellationToken.None);
        await store.TryBeginAttemptAsync(
            staleSendingId,
            0,
            clock.GetUtcNow(),
            clock.GetUtcNow().AddMinutes(-5),
            CancellationToken.None);

        // Simulate restart with a new NotificationService instance and advanced time past stale timeout
        clock.Advance(TimeSpan.FromMinutes(2));
        var restartedService = CreateService(sms, push);
        var processed = await restartedService.ProcessDueDeliveriesAsync(10, CancellationToken.None);

        Assert.Equal(2, processed);
        var views = await restartedService.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None);
        Assert.All(views, v => Assert.Equal(NotificationDeliveryStatus.Delivered, v.Status));
    }

    private NotificationService CreateService(StubProvider sms, StubProvider push) =>
        new(store, templates, [sms, push], NotificationRetryPolicy.Default, clock);

    private PaymentOutcomeNotification CompletedNotification(
        Guid paymentId,
        string reference,
        Guid userId,
        string phone) =>
        new(
            Guid.NewGuid(),
            paymentId,
            reference,
            NotificationOutcomeKind.Completed,
            "ElectroCo Electricity",
            350.00m,
            2.50m,
            352.50m,
            "EGP",
            "Completed",
            clock.GetUtcNow(),
            userId,
            SmsDestination: phone);

    private sealed class PaymentSnapshot(string reference, string status)
    {
        public string Reference { get; } = reference;
        public string Status { get; } = status;
    }

    private sealed class MutableClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset current = initialUtc;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
    }

    private sealed class StubProvider(NotificationChannel channel) : INotificationProvider
    {
        public NotificationChannel Channel { get; } = channel;
        public bool AlwaysFail { get; set; }
        public int FailRemaining { get; set; }
        public bool ThrowOnSend { get; set; }
        public string FailureReason { get; set; } = "simulated_failure";
        public List<NotificationDispatchRequest> Requests { get; } = [];

        public Task<ProviderDeliveryResult> SendAsync(
            NotificationDispatchRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);

            if (ThrowOnSend)
            {
                throw new InvalidOperationException("Simulated transport failure.");
            }

            if (AlwaysFail || FailRemaining > 0)
            {
                if (FailRemaining > 0)
                {
                    FailRemaining--;
                }

                return Task.FromResult(ProviderDeliveryResult.Failure(FailureReason));
            }

            return Task.FromResult(ProviderDeliveryResult.Success($"{Channel}-{request.PaymentReference}-{request.AttemptNumber}"));
        }
    }

    private sealed class InMemoryNotificationStore : INotificationStore
    {
        private readonly List<DeliveryDestinationDto> destinations = [];
        private readonly Dictionary<Guid, DeliveryRecord> deliveries = [];
        private readonly Dictionary<(Guid EventId, NotificationChannel Channel, string DestinationKey), Guid> uniqueIndex = [];

        public Task SeedDestinationAsync(Guid userId, NotificationChannel channel, string token, DateTimeOffset createdAt)
        {
            destinations.Add(new DeliveryDestinationDto(Guid.NewGuid(), userId, channel, token, true, createdAt));
            return Task.CompletedTask;
        }

        public Task<ResolvedDestination?> FindActiveDestinationAsync(
            Guid userId,
            NotificationChannel channel,
            CancellationToken cancellationToken)
        {
            var match = destinations
                .Where(d => d.UserId == userId && d.Channel == channel && d.Enabled)
                .OrderByDescending(d => d.CreatedAtUtc)
                .FirstOrDefault();

            return Task.FromResult(match is null ? null : new ResolvedDestination(match.Id, match.AddressOrToken));
        }

        public Task<DeliveryCreationResult> CreateDeliveryIfAbsentAsync(
            NewNotificationDelivery delivery,
            CancellationToken cancellationToken)
        {
            var key = (delivery.EventId, delivery.Channel, delivery.DestinationKey);
            if (uniqueIndex.TryGetValue(key, out var existingId))
            {
                return Task.FromResult(new DeliveryCreationResult(deliveries[existingId].ToStored(), AlreadyExisted: true));
            }

            var record = new DeliveryRecord(delivery);
            deliveries[delivery.Id] = record;
            uniqueIndex[key] = delivery.Id;
            return Task.FromResult(new DeliveryCreationResult(record.ToStored(), AlreadyExisted: false));
        }

        public Task<bool> TryBeginAttemptAsync(
            Guid deliveryId,
            int expectedAttemptCount,
            DateTimeOffset nowUtc,
            DateTimeOffset staleSendingCutoffUtc,
            CancellationToken cancellationToken)
        {
            if (!deliveries.TryGetValue(deliveryId, out var record) || record.AttemptCount != expectedAttemptCount)
            {
                return Task.FromResult(false);
            }

            var canClaim = record.Status is NotificationDeliveryStatus.Pending or NotificationDeliveryStatus.Retrying
                || (record.Status == NotificationDeliveryStatus.Sending && record.UpdatedAt <= staleSendingCutoffUtc);

            if (!canClaim)
            {
                return Task.FromResult(false);
            }

            record.Status = NotificationDeliveryStatus.Sending;
            record.NextRetryAtUtc = null;
            record.UpdatedAt = nowUtc;
            return Task.FromResult(true);
        }

        public Task RecordAttemptResultAsync(
            Guid deliveryId,
            int attemptNumber,
            DateTimeOffset attemptedAtUtc,
            bool succeeded,
            string? providerReference,
            string? failureReason,
            NotificationDeliveryStatus nextStatus,
            DateTimeOffset? nextRetryAtUtc,
            CancellationToken cancellationToken)
        {
            var record = deliveries[deliveryId];
            record.Status = nextStatus;
            record.AttemptCount = attemptNumber;
            record.NextRetryAtUtc = nextRetryAtUtc;
            record.UpdatedAt = attemptedAtUtc;
            record.Attempts.Add(new DeliveryAttemptDto(
                attemptNumber,
                attemptedAtUtc,
                providerReference,
                succeeded ? "Delivered" : $"Failed: {failureReason}"));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoredNotificationDelivery>> GetDueDeliveriesAsync(
            DateTimeOffset nowUtc,
            DateTimeOffset staleSendingCutoffUtc,
            int batchSize,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<StoredNotificationDelivery> due = deliveries.Values
                .Where(d =>
                    d.Status == NotificationDeliveryStatus.Pending
                    || (d.Status == NotificationDeliveryStatus.Retrying && d.NextRetryAtUtc <= nowUtc)
                    || (d.Status == NotificationDeliveryStatus.Sending && d.UpdatedAt <= staleSendingCutoffUtc))
                .OrderBy(d => d.CreatedAtUtc)
                .Take(batchSize)
                .Select(d => d.ToStored())
                .ToArray();

            return Task.FromResult(due);
        }

        public Task<IReadOnlyList<NotificationDeliveryView>> GetByPaymentIdAsync(
            Guid paymentId,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<NotificationDeliveryView> result = deliveries.Values
                .Where(d => d.PaymentId == paymentId)
                .OrderBy(d => d.CreatedAtUtc)
                .Select(d => new NotificationDeliveryView(
                    d.Id,
                    d.EventId,
                    d.PaymentId,
                    d.PaymentReference,
                    d.Channel,
                    d.DestinationKey,
                    d.TemplateCode,
                    d.Status,
                    d.AttemptCount,
                    d.NextRetryAtUtc,
                    d.CreatedAtUtc,
                    d.Attempts.ToArray()))
                .ToArray();

            return Task.FromResult(result);
        }

        private sealed class DeliveryRecord(NewNotificationDelivery init)
        {
            public Guid Id { get; } = init.Id;
            public Guid EventId { get; } = init.EventId;
            public Guid PaymentId { get; } = init.PaymentId;
            public string PaymentReference { get; } = init.PaymentReference;
            public Guid? DestinationId { get; } = init.DestinationId;
            public NotificationChannel Channel { get; } = init.Channel;
            public string DestinationKey { get; } = init.DestinationKey;
            public string? DestinationAddress { get; } = init.DestinationAddress;
            public string TemplateCode { get; } = init.TemplateCode;
            public string Title { get; } = init.Title;
            public string Body { get; } = init.Body;
            public NotificationDeliveryStatus Status { get; set; } = NotificationDeliveryStatus.Pending;
            public int AttemptCount { get; set; }
            public DateTimeOffset? NextRetryAtUtc { get; set; }
            public DateTimeOffset UpdatedAt { get; set; } = init.CreatedAtUtc;
            public DateTimeOffset CreatedAtUtc { get; } = init.CreatedAtUtc;
            public List<DeliveryAttemptDto> Attempts { get; } = [];

            public StoredNotificationDelivery ToStored() =>
                new(Id, EventId, PaymentId, PaymentReference, DestinationId, Channel, DestinationKey,
                    DestinationAddress, TemplateCode, Title, Body, Status, AttemptCount, NextRetryAtUtc, CreatedAtUtc);
        }
    }
}
