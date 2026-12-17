using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Payments;

namespace PayLink.Api.Payments;

public sealed class OperationsWorker(IServiceScopeFactory scopes, PaymentWorkerOptions options,
    ILogger<OperationsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundWorker) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<NetCoBatches>().RunAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("NetCo processing failed ({ErrorType}). Will retry.", ex.GetType().Name);
            }
            try
            {
                using var scope = scopes.CreateScope();
                var status = await scope.ServiceProvider.GetRequiredService<OperationsReader>().ReadAsync(stoppingToken);
                if (status.Degraded)
                    logger.LogWarning("PayLink delivery or settlement degraded. {Status}", status);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Operations probe unavailable ({ErrorType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
