using System.Threading.Channels;
using PayLink.Application.Payments;
using PayLink.Infrastructure.Payments;

namespace PayLink.Api.Payments;

public sealed class PaymentWorkerOptions
{
    public const string SectionName = "Payments";

    public bool EnableBackgroundWorker { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 2;
    public int DispatchConcurrency { get; set; } = 3;
    public int BatchSize { get; set; } = 25;
    public int PendingCallbackTimeoutMinutes { get; set; } = 15;
}

public sealed class PaymentDispatchSignal
{
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(1);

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
            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Payment dispatch cycle failed; will retry on next poll.");
            }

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
        using var scope = scopeFactory.CreateScope();
        var dispatchStore = scope.ServiceProvider.GetRequiredService<PostgresPaymentDispatchStore>();
        var dispatchService = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();

        // The channel is a coalescing wake-up, not a durable queue. Read the oldest
        // eligible holds first, including any that survived a process restart.
        signal.TryDequeue(out _);
        var batchSize = Math.Max(1, options.BatchSize);
        var pending = await dispatchStore.ListPendingDispatchesAsync(batchSize, cancellationToken);
        var parallel = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Clamp(options.DispatchConcurrency, 1, 32)
        };
        await Parallel.ForEachAsync(pending, parallel, async (reference, ct) =>
        {
            // Each payment needs its own DbContext and transaction.
            await using var child = scopeFactory.CreateAsyncScope();
            var service = child.ServiceProvider.GetRequiredService<PaymentDispatchService>();
            await service.DispatchAsync(reference, ct);
        });
        if (pending.Count == batchSize) signal.Enqueue(pending[^1]);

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
}
