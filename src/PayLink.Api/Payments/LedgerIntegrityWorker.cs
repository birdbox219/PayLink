using PayLink.Application.Accounts;
using PayLink.Domain.SharedKernel;

namespace PayLink.Api.Payments;

// Check the last closed Cairo day after startup and on each date change.
// Re-running is safe: the job never posts corrections or changes the ledger.
public sealed class LedgerIntegrityWorker(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<LedgerIntegrityWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        DateOnly? checkedThrough = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var day = CairoBusinessDate.FromUtc(clock.GetUtcNow()).AddDays(-1);
            if (checkedThrough == day) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var job = scope.ServiceProvider.GetRequiredService<ILedgerIntegrityJob>();
                var report = await job.RunAsync(day, stoppingToken);
                if (report.IsClean)
                    logger.LogInformation("Ledger integrity clean for {BusinessDate}, zero variance", day);
                else
                    logger.LogError("Ledger integrity failed for {BusinessDate}: {Count} findings, {Variance} EGP absolute variance. Review the ledger-integrity report.",
                        day, report.Findings.Count, report.Variance);
                checkedThrough = day;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Ledger integrity check failed for {BusinessDate}. Retrying next minute.", day);
            }
        }
    }
}
