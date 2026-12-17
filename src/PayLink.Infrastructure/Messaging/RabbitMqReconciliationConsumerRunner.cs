using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayLink.Application.Events;
using PayLink.Application.Reconciliation;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PayLink.Infrastructure.Messaging;

public sealed class RabbitMqReconciliationConsumerRunner(
    RabbitMqConnectionProvider connections,
    IServiceScopeFactory scopeFactory,
    RabbitMqOptions options,
    MessagingMetrics metrics,
    ILogger<RabbitMqReconciliationConsumerRunner> logger)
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
            logger.LogWarning("RabbitMQ reconciliation consumer channel closed: {ReplyText}", args.ReplyText);
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, args) =>
        {
            var deliveryAttempt = GetRetryCount(args.BasicProperties.Headers);
            try
            {
                var envelope = JsonSerializer.Deserialize<IntegrationEventEnvelope>(args.Body.Span, JsonSerializerOptions.Web);
                var payload = envelope is null
                    ? null
                    : JsonSerializer.Deserialize<SettlementFileOutboxPayload>(envelope.PayloadJson, JsonSerializerOptions.Web);

                if (envelope is null || payload is null)
                {
                    await DeadLetterAsync(channel, args, deliveryAttempt, "Malformed settlement file event envelope.", stoppingToken);
                    return;
                }

                var fileBytes = Convert.FromBase64String(payload.FileContentBase64);
                var message = new SettlementFileReadyEvent(
                    EventId: envelope.EventId.ToString("D"),
                    FileContent: fileBytes,
                    Manifest: new SettlementManifest(
                        payload.BillerCode,
                        payload.FileId,
                        payload.SchemaVersion,
                        payload.BusinessDate,
                        payload.CoveredFrom,
                        payload.CoveredUntil,
                        payload.IsComplete,
                        payload.RowCount,
                        payload.PrincipalControlTotal,
                        payload.Sha256Digest),
                    SourceAuthenticated: payload.SourceAuthenticated);

                using var scope = scopeFactory.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<ReconciliationWorkerConsumer>();
                await handler.HandleAsync(message, stoppingToken);

                await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                metrics.ConsumerAcked.Add(1);
            }
            catch (Exception ex) when (ex is SettlementFileValidationException or SettlementFileIdentityConflictException or FormatException)
            {
                await DeadLetterAsync(channel, args, deliveryAttempt, ex.Message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Graceful shutdown before ack.
            }
            catch (Exception exception)
            {
                if (deliveryAttempt < options.MaxConsumerRetries)
                {
                    await PublishCopyAsync(
                        channel,
                        exchange: string.Empty,
                        routingKey: options.ReconciliationRetryQueueName,
                        args,
                        deliveryAttempt + 1,
                        dlqReason: null,
                        stoppingToken);
                    await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                    metrics.ConsumerRetried.Add(1);
                    logger.LogWarning(exception, "Scheduled reconciliation retry {NextAttempt} for {MessageId}.",
                        deliveryAttempt + 1, args.BasicProperties.MessageId);
                }
                else
                {
                    await DeadLetterAsync(channel, args, deliveryAttempt, exception.Message, stoppingToken);
                }
            }
        };

        var consumerTag = await channel.BasicConsumeAsync(
            queue: options.ReconciliationQueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);

        logger.LogInformation("RabbitMQ reconciliation consumer started on queue {Queue} ({Tag}).",
            options.ReconciliationQueueName, consumerTag);

        using var registration = stoppingToken.Register(() => disconnected.TrySetCanceled(stoppingToken));
        await disconnected.Task;
    }

    private async Task DeadLetterAsync(
        IChannel channel,
        BasicDeliverEventArgs args,
        int deliveryAttempt,
        string reason,
        CancellationToken cancellationToken)
    {
        await PublishCopyAsync(
            channel,
            exchange: options.DeadLetterExchangeName,
            routingKey: options.ReconciliationDeadLetterQueueName,
            args,
            deliveryAttempt,
            reason,
            cancellationToken);
        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken);
        metrics.ConsumerDeadLettered.Add(1);
        logger.LogError("Dead-lettered settlement event {MessageId}: {Reason}.",
            args.BasicProperties.MessageId, reason);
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
