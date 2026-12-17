using System.Text;
using System.Text.Json;
using PayLink.Application.Events;
using RabbitMQ.Client;

namespace PayLink.Infrastructure.Messaging;

public sealed class RabbitMqConnectionProvider(RabbitMqOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private IConnection? connection;

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (connection is { IsOpen: true })
        {
            return connection;
        }

        await connectGate.WaitAsync(cancellationToken);
        try
        {
            if (connection is { IsOpen: true })
            {
                return connection;
            }

            if (connection is not null)
            {
                await connection.DisposeAsync();
                connection = null;
            }

            var factory = new ConnectionFactory
            {
                HostName = options.Host,
                Port = options.Port,
                VirtualHost = options.VirtualHost,
                UserName = options.Username,
                Password = options.Password,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true
            };

            connection = await factory.CreateConnectionAsync(cancellationToken);
            return connection;
        }
        finally
        {
            connectGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is not null)
        {
            await connection.DisposeAsync();
            connection = null;
        }

        connectGate.Dispose();
    }
}

public static class RabbitMqTopology
{
    public static string RoutingKeyFor(string eventType) =>
        eventType switch
        {
            PaymentEventTypes.PaymentCompleted => "payment.completed",
            PaymentEventTypes.PaymentFailed => "payment.failed",
            PaymentEventTypes.SettlementFileReady => "reconciliation.settlement-ready",
            _ => "payment.other"
        };

    public static async Task EnsureDeclaredAsync(
        IChannel channel,
        RabbitMqOptions options,
        CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(
            exchange: options.ExchangeName,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: options.DeadLetterExchangeName,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: options.NotificationDeadLetterQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.NotificationDeadLetterQueueName,
            exchange: options.DeadLetterExchangeName,
            routingKey: options.NotificationDeadLetterQueueName,
            cancellationToken: cancellationToken);

        var mainQueueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = options.DeadLetterExchangeName,
            ["x-dead-letter-routing-key"] = options.NotificationDeadLetterQueueName
        };

        await channel.QueueDeclareAsync(
            queue: options.NotificationQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: mainQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.NotificationQueueName,
            exchange: options.ExchangeName,
            routingKey: "payment.completed",
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.NotificationQueueName,
            exchange: options.ExchangeName,
            routingKey: "payment.failed",
            cancellationToken: cancellationToken);

        var retryQueueArgs = new Dictionary<string, object?>
        {
            ["x-message-ttl"] = options.ConsumerRetryDelayMilliseconds,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = options.NotificationQueueName
        };

        await channel.QueueDeclareAsync(
            queue: options.NotificationRetryQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: retryQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: options.ReconciliationDeadLetterQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.ReconciliationDeadLetterQueueName,
            exchange: options.DeadLetterExchangeName,
            routingKey: options.ReconciliationDeadLetterQueueName,
            cancellationToken: cancellationToken);

        var reconQueueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = options.DeadLetterExchangeName,
            ["x-dead-letter-routing-key"] = options.ReconciliationDeadLetterQueueName
        };

        await channel.QueueDeclareAsync(
            queue: options.ReconciliationQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: reconQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.ReconciliationQueueName,
            exchange: options.ExchangeName,
            routingKey: "reconciliation.settlement-ready",
            cancellationToken: cancellationToken);

        var reconRetryQueueArgs = new Dictionary<string, object?>
        {
            ["x-message-ttl"] = options.ConsumerRetryDelayMilliseconds,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = options.ReconciliationQueueName
        };

        await channel.QueueDeclareAsync(
            queue: options.ReconciliationRetryQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: reconRetryQueueArgs,
            cancellationToken: cancellationToken);
    }
}

public sealed class RabbitMqEventPublisher(
    RabbitMqConnectionProvider connections,
    RabbitMqOptions options,
    MessagingMetrics metrics) : IEventPublisher
{
    private readonly SemaphoreSlim topologyGate = new(1, 1);
    private IConnection? declaredConnection;

    public async Task PublishAsync(IntegrationEventEnvelope integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var connection = await connections.GetConnectionAsync(cancellationToken);
        var channelOptions = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);

        await using var channel = await connection.CreateChannelAsync(channelOptions, cancellationToken);

        if (!ReferenceEquals(declaredConnection, connection))
        {
            await topologyGate.WaitAsync(cancellationToken);
            try
            {
                if (!ReferenceEquals(declaredConnection, connection))
                {
                    await RabbitMqTopology.EnsureDeclaredAsync(channel, options, cancellationToken);
                    declaredConnection = connection;
                }
            }
            finally
            {
                topologyGate.Release();
            }
        }

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(integrationEvent, JsonSerializerOptions.Web));
        var routingKey = RabbitMqTopology.RoutingKeyFor(integrationEvent.Type);
        var properties = new BasicProperties
        {
            Persistent = true,
            DeliveryMode = DeliveryModes.Persistent,
            ContentType = "application/json",
            MessageId = integrationEvent.EventId.ToString("D"),
            CorrelationId = integrationEvent.CorrelationId,
            Type = integrationEvent.Type,
            Timestamp = new AmqpTimestamp(integrationEvent.OccurredAtUtc.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?>
            {
                ["x-event-version"] = integrationEvent.Version,
                ["x-resource-type"] = integrationEvent.ResourceType,
                ["x-resource-ref"] = integrationEvent.ResourceRef
            }
        };

        using var confirmTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        confirmTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.PublishConfirmTimeoutSeconds)));

        await channel.BasicPublishAsync(
            exchange: options.ExchangeName,
            routingKey: routingKey,
            mandatory: false,
            basicProperties: properties,
            body: body,
            cancellationToken: confirmTimeout.Token);

        metrics.OutboxPublished.Add(1);
    }
}
