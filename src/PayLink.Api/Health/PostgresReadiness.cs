using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace PayLink.Api.Health;

internal sealed class PostgresReadiness(NpgsqlDataSource database) : IHealthCheck
{
    private const string ReadinessSql = """
        SELECT
            to_regclass('public.billers') IS NOT NULL
            AND to_regclass('public.biller_services') IS NOT NULL
            AND to_regclass('public.users') IS NOT NULL
            AND to_regclass('public.wallets') IS NOT NULL
            AND to_regclass('public.payments') IS NOT NULL
            AND to_regclass('public.outbox_messages') IS NOT NULL
            AND to_regclass('public.consumer_inbox') IS NOT NULL
            AND to_regclass('public.notification_deliveries') IS NOT NULL
            AND to_regclass('public.delivery_destinations') IS NOT NULL
            AND to_regclass('public.top_ups') IS NOT NULL
            AND to_regclass('public.idempotency_records') IS NOT NULL;
        """;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var schemaCheck = database.CreateCommand(ReadinessSql);
        var schemaPresent = await schemaCheck.ExecuteScalarAsync(cancellationToken) is true;
        if (!schemaPresent)
        {
            return HealthCheckResult.Unhealthy("Required PayLink database schema is not migrated.");
        }

        await using var accessCheck = database.CreateCommand("SELECT 1 FROM billers LIMIT 1");
        await accessCheck.ExecuteScalarAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
