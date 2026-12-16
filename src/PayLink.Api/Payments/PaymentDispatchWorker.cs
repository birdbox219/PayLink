using System.Threading.Channels;
using PayLink.Application.Payments;
using PayLink.Infrastructure.Payments;

namespace PayLink.Api.Payments;

public sealed class PaymentWorkerOptions
{
    public const string SectionName = "Payments";

    public bool EnableBackgroundWorker { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 2;
    public int BatchSize { get; set; } = 25;
    public int PendingCallbackTimeoutMinutes { get; set; } = 15;
}

public sealed class PaymentDispatchSignal
{
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();

    public void Enqueue(string paymentReference)
    {
        if (!string.IsNullOrWhiteSpace(paymentReference))
        {
            _queue.Writer.TryWrite(paymentReference);
        }
    }

    public bool TryDequeue(out string? paymentReference) => _queue.Reader.TryRead(out paymentReference);
    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) => _queue.Reader.WaitToReadAsync(cancellationToken);
}

public sealed class PaymentDispatchWorker(
    IServiceScopeFactory scopeFactory,
    PaymentDispatchSignal signal,
    PaymentWorkerOptions options,
    TimeProvider clock,
    ILogger<PaymentDispatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundWorker)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunCycleAsync(stoppingToken);

            try
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var timerTask = timer.WaitForNextTickAsync(delayCts.Token).AsTask();
                var signalTask = signal.WaitToReadAsync(delayCts.Token).AsTask();
                await Task.WhenAny(timerTask, signalTask);
                delayCts.Cancel();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dispatchStore = scope.ServiceProvider.GetRequiredService<PostgresPaymentDispatchStore>();
            var dispatchService = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();

            var processed = new HashSet<string>(StringComparer.Ordinal);
            while (signal.TryDequeue(out var signaledRef) && signaledRef is not null)
            {
                if (processed.Add(signaledRef))
                {
                    await dispatchService.DispatchAsync(signaledRef, cancellationToken);
                }
            }

            var pendingRefs = await dispatchStore.ListPendingDispatchesAsync(options.BatchSize, cancellationToken);
            foreach (var paymentRef in pendingRefs)
            {
                if (processed.Add(paymentRef))
                {
                    await dispatchService.DispatchAsync(paymentRef, cancellationToken);
                }
            }

            var now = clock.GetUtcNow();
            var dueChecks = await dispatchStore.ListDueStatusChecksAsync(now, options.BatchSize, cancellationToken);
            foreach (var (paymentRef, attemptNo) in dueChecks)
            {
                await dispatchService.RunStatusCheckAsync(paymentRef, attemptNo, cancellationToken);
            }

            var callbackCutoff = now - TimeSpan.FromMinutes(Math.Max(1, options.PendingCallbackTimeoutMinutes));
            var overduePending = await dispatchStore.ListOverduePendingCallbacksAsync(callbackCutoff, options.BatchSize, cancellationToken);
            foreach (var paymentRef in overduePending)
            {
                await dispatchService.HandlePendingDeadlineExpiredAsync(paymentRef, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment dispatch cycle failed; will retry on next poll.");
        }
    }
}
