using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PayLink.Api.Messaging;
using PayLink.Application.Events;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Notifications;
using PayLink.Infrastructure.Persistence;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class RabbitMqMessagingIntegrationTests
{
    [Fact]
    public async Task OutboxPublisherWorkerHandlesDatabaseUnavailableGracefullyWithoutCrashing()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore, FailingOutboxStore>();
        services.AddSingleton<IEventPublisher, NoOpPublisher>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<OutboxPublisherProcessor>();
        await using var provider = services.BuildServiceProvider();

        using var metrics = new MessagingMetrics();
        var worker = new OutboxPublisherWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new OutboxOptions { EnablePublisherWorker = true, BatchSize = 10 },
            new RabbitMqOptions { Enabled = true },
            metrics,
            NullLogger<OutboxPublisherWorker>.Instance);

        var result = await worker.RunBatchAsync(CancellationToken.None);
        Assert.Equal(new OutboxPublishBatchResult(0, 0, 0), result);
    }

    [Fact]
    public async Task RabbitMqPublisherThrowsGracefullyWhenBrokerIsUnavailable()
    {
        var options = new RabbitMqOptions
        {
            Host = "127.0.0.1",
            Port = 59999,
            Enabled = true
        };
        using var metrics = new MessagingMetrics();
        await using var connections = new RabbitMqConnectionProvider(options);
        var publisher = new RabbitMqEventPublisher(connections, options, metrics);

        var envelope = OutboxEventFactory.CreateCompleted(
            Guid.NewGuid(),
            "corr-unreachable",
            new PaymentCompletedEvent(
                Guid.NewGuid(),
                "PL-UNREACHABLE",
                "ElectroCo",
                100m,
                2.50m,
                102.50m,
                "EGP",
                "Completed",
                DateTimeOffset.UtcNow,
                Guid.NewGuid()),
            DateTimeOffset.UtcNow);

        await Assert.ThrowsAnyAsync<Exception>(() => publisher.PublishAsync(envelope, CancellationToken.None));
    }

    [DockerFact]
    public async Task RabbitMqContainer_EndToEndPublishConsumeDeduplicateAndDeadLetter()
    {
        await using var container = new RabbitMqBuilder()
            .WithImage("rabbitmq:4-management-alpine")
            .WithUsername("paylink")
            .WithPassword("paylink_test")
            .Build();
        await container.StartAsync();

        var amqpUri = new Uri(container.GetConnectionString());
        var userInfo = amqpUri.UserInfo.Split(':', 2);
        var rabbitOptions = new RabbitMqOptions
        {
            Host = amqpUri.Host,
            Port = amqpUri.Port,
            Username = userInfo.Length > 0 && !string.IsNullOrEmpty(userInfo[0])
                ? Uri.UnescapeDataString(userInfo[0])
                : "paylink",
            Password = userInfo.Length > 1 && !string.IsNullOrEmpty(userInfo[1])
                ? Uri.UnescapeDataString(userInfo[1])
                : "paylink_test",
            ConsumerRetryDelayMilliseconds = 200,
            MaxConsumerRetries = 2
        };

        var inbox = new InMemoryInbox();
        var notifications = new TrackingNotificationService();
        using var metrics = new MessagingMetrics();

        var services = new ServiceCollection();
        services.AddSingleton<IConsumerInbox>(inbox);
        services.AddSingleton<INotificationService>(notifications);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped(sp => new PaymentOutcomeEventConsumer(
            sp.GetRequiredService<IConsumerInbox>(),
            sp.GetRequiredService<INotificationService>(),
            sp.GetRequiredService<TimeProvider>(),
            rabbitOptions.MaxConsumerRetries));
        await using var provider = services.BuildServiceProvider();

        await using var connections = new RabbitMqConnectionProvider(rabbitOptions);
        var publisher = new RabbitMqEventPublisher(connections, rabbitOptions, metrics);
        var runner = new RabbitMqNotificationConsumerRunner(
            connections,
            provider.GetRequiredService<IServiceScopeFactory>(),
            rabbitOptions,
            metrics,
            NullLogger<RabbitMqNotificationConsumerRunner>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var consumerTask = runner.ConsumeUntilDisconnectedAsync(cts.Token);

        var completedEvent = OutboxEventFactory.CreateCompleted(
            Guid.NewGuid(),
            "corr-rmq-1",
            new PaymentCompletedEvent(
                Guid.NewGuid(),
                "PL-RMQ-1",
                "ElectroCo Electricity",
                350.00m,
                2.50m,
                352.50m,
                "EGP",
                "Completed",
                DateTimeOffset.UtcNow,
                Guid.NewGuid(),
                SmsDestination: "+201001234567"),
            DateTimeOffset.UtcNow);

        // Publish same event twice (simulates outbox crash + republication)
        await publisher.PublishAsync(completedEvent, cts.Token);
        await publisher.PublishAsync(completedEvent, cts.Token);

        // Publish unsupported version -> must go to DLQ
        await publisher.PublishAsync(completedEvent with { EventId = Guid.NewGuid(), Version = 99 }, cts.Token);

        // Wait until valid event is handled and DLQ receives unsupported version
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (notifications.Count == 1 && await GetMessageCountAsync(connections, rabbitOptions.NotificationDeadLetterQueueName) >= 1)
            {
                break;
            }

            await Task.Delay(100, cts.Token);
        }

        Assert.Equal(1, notifications.Count);
        Assert.Equal(1u, await GetMessageCountAsync(connections, rabbitOptions.NotificationDeadLetterQueueName));

        cts.Cancel();
        try
        {
            await consumerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<uint> GetMessageCountAsync(RabbitMqConnectionProvider connections, string queueName)
    {
        var conn = await connections.GetConnectionAsync(CancellationToken.None);
        await using var ch = await conn.CreateChannelAsync();
        var ok = await ch.QueueDeclarePassiveAsync(queueName);
        return ok.MessageCount;
    }

    private sealed class FailingOutboxStore : IOutboxStore
    {
        public Task<IReadOnlyList<OutboxMessageRecord>> ClaimBatchAsync(
            int batchSize, DateTimeOffset nowUtc, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated database outage.");

        public Task MarkPublishedAsync(Guid eventId, DateTimeOffset publishedAtUtc, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPublishFailureAsync(
            Guid eventId, DateTimeOffset attemptedAtUtc, DateTimeOffset nextRetryAtUtc, string error, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class NoOpPublisher : IEventPublisher
    {
        public Task PublishAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class InMemoryInbox : IConsumerInbox
    {
        private readonly HashSet<Guid> handled = [];
        public Task<bool> HasHandledAsync(Guid eventId, string consumerName, CancellationToken cancellationToken)
        {
            lock (handled)
            {
                return Task.FromResult(handled.Contains(eventId));
            }
        }

        public Task MarkHandledAsync(Guid eventId, string consumerName, DateTimeOffset handledAtUtc, CancellationToken cancellationToken)
        {
            lock (handled)
            {
                handled.Add(eventId);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class TrackingNotificationService : INotificationService
    {
        private int count;
        public int Count => Volatile.Read(ref count);

        public Task<NotificationProcessResult> NotifyPaymentOutcomeAsync(
            PaymentOutcomeNotification notification, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            return Task.FromResult(new NotificationProcessResult(notification.EventId, notification.PaymentReference, []));
        }

        public Task<int> ProcessDueDeliveriesAsync(int batchSize, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<NotificationDeliveryView>> GetDeliveriesByPaymentAsync(
            Guid paymentId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NotificationDeliveryView>>([]);
    }

    private sealed class DockerFactAttribute : FactAttribute
    {
        public DockerFactAttribute()
        {
            if (!IsDockerAvailable())
            {
                Skip = "Start a local Docker daemon to run Testcontainers.RabbitMq integration tests.";
            }
        }

        private static bool IsDockerAvailable()
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCKER_HOST")))
            {
                return true;
            }

            return OperatingSystem.IsWindows()
                ? File.Exists(@"\\.\pipe\dockerDesktopLinuxEngine") || File.Exists(@"\\.\pipe\docker_engine")
                : File.Exists("/var/run/docker.sock");
        }
    }
}
