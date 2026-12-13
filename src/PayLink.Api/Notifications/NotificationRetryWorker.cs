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
        using var timer = new PeriodicTimer(interval);

        await RunBatchAsync(stoppingToken);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunBatchAsync(stoppingToken);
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
