using PayLink.Application.Notifications;
using PayLink.Infrastructure.Notifications;

namespace PayLink.Api.Notifications;

public sealed class NotificationRetryWorker(
    IServiceScopeFactory scopeFactory,
    NotificationOptions options,
    ILogger<NotificationRetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundWorker)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds));
        // A full batch suggests additional eligible work. Keep claim transactions
        // bounded, but avoid imposing the idle polling delay on a busy queue.
        while (!stoppingToken.IsCancellationRequested)
        {
            var batch = await RunBatchAsync(stoppingToken);
            if (batch > 0 && batch == options.BatchSize)
            {
                continue;
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    internal async Task<int> RunBatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();
            return await notifications.ProcessDueDeliveriesAsync(options.BatchSize, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Notification retry worker failed to process due deliveries.");
            return 0;
        }
    }
}
