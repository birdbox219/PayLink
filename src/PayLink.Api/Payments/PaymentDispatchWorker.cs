using PayLink.Application.Payments;
using PayLink.Infrastructure.Payments;

namespace PayLink.Api.Payments;

public sealed class PaymentDispatchSignal
{
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

    public void Notify()
    {
        if (_signal.CurrentCount < 32)
        {
            _signal.Release();
        }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _signal.WaitAsync(timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}

public sealed class PaymentDispatchWorker(
    IServiceScopeFactory scopeFactory,
    PaymentDispatchSignal signal,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<PaymentDispatchWorker> logger) : BackgroundService
{
    private readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(
        Math.Max(100, configuration.GetValue("Payments:DispatchPollIntervalMs", 1000)));
    private readonly bool _enabled = configuration.GetValue("Payments:EnableDispatchWorker", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            logger.LogInformation("Payment dispatch worker is disabled via configuration.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Payment dispatch cycle failed; retrying after poll interval.");
            }

            await signal.WaitAsync(_pollInterval, stoppingToken);
        }
    }

    internal async Task<int> RunBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dispatchStore = scope.ServiceProvider.GetRequiredService<PostgresPaymentDispatchStore>();
        var dispatchService = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
        var processed = 0;

        var now = clock.GetUtcNow();
        var claimed = await dispatchStore.ClaimPendingDispatchesAsync(
            batchSize: 10,
            nowUtc: now,
            leaseDuration: TimeSpan.FromSeconds(30),
            cancellationToken: cancellationToken);

        foreach (var paymentReference in claimed)
        {
            await dispatchService.DispatchAsync(paymentReference, cancellationToken);
            processed++;
        }

        var dueChecks = await dispatchStore.GetDueStatusChecksAsync(
            batchSize: 10,
            nowUtc: now,
            cancellationToken: cancellationToken);

        foreach (var check in dueChecks)
        {
            await dispatchService.RunStatusCheckAsync(check.PaymentReference, check.AttemptNumber, cancellationToken);
            processed++;
        }

        return processed;
    }
}
