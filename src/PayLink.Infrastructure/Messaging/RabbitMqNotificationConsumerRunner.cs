using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayLink.Application.Events;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PayLink.Infrastructure.Messaging;

public sealed class RabbitMqNotificationConsumerRunner(
    RabbitMqConnectionProvider connections,
    IServiceScopeFactory scopeFactory,
    RabbitMqOptions options,
    MessagingMetrics metrics,
    ILogger<RabbitMqNotificationConsumerRunner> logger)
{
    public async Task ConsumeUntilDisconnectedAsync(CancellationToken stoppingToken)
    {
        var connection = await connections.GetConnectionAsync(stoppingToken);
        var channelOptions = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);

        await using var channel = await connection.CreateChannelAsync(channelOptions, stoppingToken);
        await RabbitMqTopology.EnsureDeclaredAsync(channel, options, stoppingToken);
        await channel.BasicQosAsync(0, options.PrefetchCount, global: false, stoppingToken);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, args) =>
        {
            logger.LogWarning("RabbitMQ notification consumer channel closed: {ReplyText}", args.ReplyText);
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, args) =>
        {
            var deliveryAttempt = GetRetryCount(args.BasicProperties.Headers);
            try
            {
                using var scope = scopeFactory.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<PaymentOutcomeEventConsumer>();
                var decision = await handler.HandleAsync(args.Body.ToArray(), deliveryAttempt, stoppingToken);

                switch (decision.Outcome)
                {
                    case EventConsumeOutcome.Ack:
                        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                        metrics.ConsumerAcked.Add(1);
                        if (decision.Deduplicated)
                        {
                            logger.LogInformation("Deduplicated already-handled event {MessageId}.", args.BasicProperties.MessageId);
                        }
                        break;

                    case EventConsumeOutcome.Retry:
                        await PublishCopyAsync(
                            channel,
                            exchange: string.Empty,
                            routingKey: options.NotificationRetryQueueName,
                            args,
                            deliveryAttempt + 1,
                            dlqReason: null,
                            stoppingToken);
                        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                        metrics.ConsumerRetried.Add(1);
                        logger.LogWarning(
                            "Scheduled retry {NextAttempt} for event {MessageId}: {Reason}.",
                            deliveryAttempt + 1,
                            args.BasicProperties.MessageId,
                            decision.Reason);
                        break;

                    case EventConsumeOutcome.DeadLetter:
                        await PublishCopyAsync(
                            channel,
                            exchange: options.DeadLetterExchangeName,
                            routingKey: options.NotificationDeadLetterQueueName,
                            args,
                            deliveryAttempt,
                            decision.Reason,
                            stoppingToken);
                        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                        metrics.ConsumerDeadLettered.Add(1);
                        logger.LogError(
                            "Dead-lettered event {MessageId} after attempt {Attempt}: {Reason}.",
                            args.BasicProperties.MessageId,
                            deliveryAttempt,
                            decision.Reason);
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutting down before ack; broker will redeliver unacknowledged message on restart.
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Unexpected failure handling RabbitMQ delivery {MessageId}; requeueing.",
                    args.BasicProperties.MessageId);
                try
                {
                    await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, stoppingToken);
                }
                catch
                {
                    // Ignore if channel already closed.
                }
            }
        };

        var consumerTag = await channel.BasicConsumeAsync(
            queue: options.NotificationQueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);

        logger.LogInformation("RabbitMQ notification consumer started on queue {Queue} ({Tag}).",
            options.NotificationQueueName, consumerTag);

        using var registration = stoppingToken.Register(() => disconnected.TrySetCanceled(stoppingToken));
        await disconnected.Task;
    }

    private async Task PublishCopyAsync(
        IChannel channel,
        string exchange,
        string routingKey,
        BasicDeliverEventArgs source,
        int retryCount,
        string? dlqReason,
        CancellationToken cancellationToken)
    {
        var headers = source.BasicProperties.Headers is not null
            ? new Dictionary<string, object?>(source.BasicProperties.Headers)
            : [];
        headers["x-retry-count"] = retryCount;
        if (!string.IsNullOrWhiteSpace(dlqReason))
        {
            headers["x-dlq-reason"] = Encoding.UTF8.GetBytes(dlqReason);
        }

        var properties = new BasicProperties
        {
            Persistent = true,
            DeliveryMode = DeliveryModes.Persistent,
            ContentType = source.BasicProperties.ContentType ?? "application/json",
            MessageId = source.BasicProperties.MessageId,
            CorrelationId = source.BasicProperties.CorrelationId,
            Type = source.BasicProperties.Type,
            Timestamp = source.BasicProperties.Timestamp,
            Headers = headers
        };

        using var confirmTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        confirmTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.PublishConfirmTimeoutSeconds)));

        await channel.BasicPublishAsync(
            exchange: exchange,
            routingKey: routingKey,
            mandatory: false,
            basicProperties: properties,
            body: source.Body,
            cancellationToken: confirmTimeout.Token);
    }

    private static int GetRetryCount(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue("x-retry-count", out var raw) || raw is null)
        {
            return 0;
        }

        return raw switch
        {
            int i => i,
            long l => (int)l,
            byte b => b,
            sbyte sb => sb,
            short s => s,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            _ => 0
        };
    }
}
