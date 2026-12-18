using PayLink.Application.Events;
using PayLink.Infrastructure.Messaging;

namespace PayLink.Api.Messaging;

public sealed class OutboxPublisherWorker(
    IServiceScopeFactory scopeFactory,
    OutboxOptions outboxOptions,
    RabbitMqOptions rabbitMqOptions,
    MessagingMetrics metrics,
    ILogger<OutboxPublisherWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!outboxOptions.EnablePublisherWorker || !rabbitMqOptions.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, outboxOptions.PollIntervalSeconds));
        // A full batch suggests additional eligible work. Keep claim transactions
        // bounded, but avoid imposing the idle polling delay on a busy queue.
        while (!stoppingToken.IsCancellationRequested)
        {
            var batch = await RunBatchAsync(stoppingToken);
            if (batch.Published > 0 && batch.Failed == 0 && batch.Published == outboxOptions.BatchSize)
            {
                continue;
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    public async Task<OutboxPublishBatchResult> RunBatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<OutboxPublisherProcessor>();
            var result = await processor.PublishPendingBatchAsync(outboxOptions.BatchSize, cancellationToken);

            if (result.Failed > 0)
            {
                metrics.OutboxPublishFailures.Add(result.Failed);
                logger.LogWarning(
                    "Outbox publish batch completed with failures: claimed={Claimed}, published={Published}, failed={Failed}.",
                    result.Claimed, result.Published, result.Failed);
            }
            else if (result.Published > 0)
            {
                logger.LogInformation("Outbox published {Published} event(s).", result.Published);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new OutboxPublishBatchResult(0, 0, 0);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Outbox publisher iteration failed; will retry on next poll.");
            return new OutboxPublishBatchResult(0, 0, 0);
        }
    }
}

public sealed class RabbitMqNotificationConsumerWorker(
    RabbitMqNotificationConsumerRunner runner,
    RabbitMqOptions options,
    ILogger<RabbitMqNotificationConsumerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.ConsumeUntilDisconnectedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "RabbitMQ notification consumer unavailable; reconnecting in 5 seconds.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}

public sealed class RabbitMqReconciliationConsumerWorker(
    RabbitMqReconciliationConsumerRunner runner,
    RabbitMqOptions options,
    ILogger<RabbitMqReconciliationConsumerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.ConsumeUntilDisconnectedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "RabbitMQ reconciliation consumer unavailable; reconnecting in 5 seconds.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
