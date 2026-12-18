using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Accounts;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Api.Observability;

public sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    public bool EnableBackgroundMetrics { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 15;
}

public sealed class PayLinkTelemetry : IDisposable
{
    public const string MeterName = "PayLink.Api";
    public const string ActivitySourceName = "PayLink.Api";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> paymentAuthorizations;
    private readonly Counter<long> billerDispatches;
    private readonly Histogram<double> billerDispatchDurationMs;

    private long outboxPending;
    private long outboxLate;
    private double outboxOldestAgeSeconds;
    private long notificationsUndelivered;
    private long notificationsLate;
    private long netCoOverdueBatches;
    private long ledgerVarianceFindings;
    private long brokerAvailable = 1;

    public ActivitySource ActivitySource { get; } = new(ActivitySourceName);

    public PayLinkTelemetry()
    {
        paymentAuthorizations = meter.CreateCounter<long>(
            "paylink_payment_authorizations_total",
            description: "Total payment authorization responses by channel and HTTP status code.");
        billerDispatches = meter.CreateCounter<long>(
            "paylink_biller_dispatch_total",
            description: "Total biller HTTP dispatch calls by provider and outcome.");
        billerDispatchDurationMs = meter.CreateHistogram<double>(
            "paylink_biller_dispatch_duration_ms",
            description: "Biller HTTP request duration in milliseconds.");

        meter.CreateObservableGauge("paylink_outbox_pending", () => Volatile.Read(ref outboxPending));
        meter.CreateObservableGauge("paylink_outbox_late", () => Volatile.Read(ref outboxLate));
        meter.CreateObservableGauge("paylink_outbox_oldest_age_seconds", () => Volatile.Read(ref outboxOldestAgeSeconds));
        meter.CreateObservableGauge("paylink_notifications_undelivered", () => Volatile.Read(ref notificationsUndelivered));
        meter.CreateObservableGauge("paylink_notifications_late", () => Volatile.Read(ref notificationsLate));
        meter.CreateObservableGauge("paylink_netco_overdue_batches", () => Volatile.Read(ref netCoOverdueBatches));
        meter.CreateObservableGauge("paylink_ledger_variance_findings", () => Volatile.Read(ref ledgerVarianceFindings));
        meter.CreateObservableGauge("paylink_broker_available", () => Volatile.Read(ref brokerAvailable));
    }

    public void RecordAuthorization(string channel, int statusCode)
    {
        paymentAuthorizations.Add(
            1,
            new KeyValuePair<string, object?>("channel", channel),
            new KeyValuePair<string, object?>("status_code", statusCode));
    }

    public void RecordBillerDispatch(string biller, string outcome, double elapsedMs)
    {
        billerDispatches.Add(
            1,
            new KeyValuePair<string, object?>("biller", biller),
            new KeyValuePair<string, object?>("outcome", outcome));
        billerDispatchDurationMs.Record(
            elapsedMs,
            new KeyValuePair<string, object?>("biller", biller),
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    public void UpdateOperationalSnapshot(
        OperationalStatus status,
        double oldestOutboxAgeSeconds,
        long varianceFindings)
    {
        Volatile.Write(ref outboxPending, status.Backlog.Unpublished);
        Volatile.Write(ref outboxLate, status.Backlog.LateOutbox);
        Volatile.Write(ref outboxOldestAgeSeconds, Math.Max(0, oldestOutboxAgeSeconds));
        Volatile.Write(ref notificationsUndelivered, status.Backlog.Undelivered);
        Volatile.Write(ref notificationsLate, status.Backlog.LateDeliveries);
        Volatile.Write(ref netCoOverdueBatches, status.Backlog.OverdueBatches);
        Volatile.Write(ref ledgerVarianceFindings, varianceFindings);
        Volatile.Write(ref brokerAvailable, string.Equals(status.Broker, "Unavailable", StringComparison.Ordinal) ? 0 : 1);
    }

    public void Dispose()
    {
        ActivitySource.Dispose();
        meter.Dispose();
    }
}

public sealed class OperationalMetricsWorker(
    IServiceScopeFactory scopeFactory,
    PayLinkTelemetry telemetry,
    ObservabilityOptions options,
    TimeProvider clock,
    ILogger<OperationalMetricsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundMetrics)
        {
            return;
        }

        // Initial small delay avoids delaying app startup while still populating gauges quickly.
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

        var interval = TimeSpan.FromSeconds(Math.Clamp(options.PollIntervalSeconds, 5, 300));
        using var timer = new PeriodicTimer(interval);

        do
        {
            await RefreshOnceAsync(stoppingToken);
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PayLinkDbContext>();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsReader>();
            var integrity = scope.ServiceProvider.GetRequiredService<ILedgerIntegrityJob>();

            var status = await operations.ReadAsync(cancellationToken);
            var oldestAge = await db.Database
                .SqlQuery<double>(
                    $"""SELECT coalesce(EXTRACT(EPOCH FROM (now() - min("OccurredAt"))), 0)::double precision AS "Value" FROM outbox_messages WHERE "PublishedAt" IS NULL""")
                .SingleAsync(cancellationToken);

            var today = CairoBusinessDate.FromUtc(clock.GetUtcNow());
            var report = await integrity.RunAsync(today, cancellationToken);
            telemetry.UpdateOperationalSnapshot(status, oldestAge, report.Findings.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Operational metrics snapshot skipped; will retry.");
        }
    }
}
