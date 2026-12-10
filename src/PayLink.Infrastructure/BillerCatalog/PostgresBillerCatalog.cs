using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.BillerCatalog;
using PayLink.Application.BillerIntegration;
using PayLink.Domain.BillerCatalog;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.BillerCatalog;

public sealed class PostgresBillerCatalog(PayLinkDbContext database, IBillerAdapterFactory adapters, TimeProvider clock)
    : IBillerCatalog
{
    public async Task<IReadOnlyList<CatalogBiller>> ListBillersAsync(bool includeDisabled, CancellationToken cancellationToken) =>
        await database.Billers.AsNoTracking().Where(row => includeDisabled || row.Active).OrderBy(row => row.Code)
            .Select(row => new CatalogBiller(row.Code, row.Name, row.Adapter, row.Active, row.Version))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<CatalogService>?> ListServicesAsync(string biller, bool includeDisabled,
        CancellationToken cancellationToken)
    {
        if (!await database.Billers.AnyAsync(row => row.Code == biller && (includeDisabled || row.Active),
            cancellationToken))
        {
            return null;
        }

        var rows = await database.Services.AsNoTracking()
            .Where(row => row.BillerCode == biller && (includeDisabled || row.Active))
            .OrderBy(row => row.Code).ToListAsync(cancellationToken);
        return rows.Select(row => new CatalogService(row.BillerCode, row.Code,
            new ServiceDefinition(row.Name, row.Active, row.InquiryMode, row.Minimum, row.Maximum,
                JsonSerializer.Deserialize<ServiceInputField[]>(row.InputFields) ?? []), row.Version)).ToArray();
    }

    public async Task<CatalogWriteResult> SaveBillerAsync(CatalogBiller biller, long? expectedVersion, string actor,
        CancellationToken cancellationToken)
    {
        if (!adapters.IsRegistered(biller.Adapter))
        {
            return CatalogWriteResult.InvalidAdapter;
        }

        var row = await database.Billers.SingleOrDefaultAsync(item => item.Code == biller.Code, cancellationToken);
        var failure = CheckVersion(row?.Version, expectedVersion);
        if (failure is not null)
        {
            return failure.Value;
        }

        if (row is not null && !string.Equals(row.Adapter, biller.Adapter, StringComparison.OrdinalIgnoreCase))
        {
            return CatalogWriteResult.InvalidAdapter;
        }

        if (row is null)
        {
            row = new BillerRow { Code = biller.Code, Name = biller.Name, Adapter = biller.Adapter };
            database.Billers.Add(row);
        }

        row.Name = biller.Name;
        row.Active = biller.Active;
        row.Version++;
        Audit(actor, biller.Code, expectedVersion, biller with { Version = row.Version });
        return await CommitAsync(cancellationToken);
    }

    public async Task<CatalogWriteResult> SaveServiceAsync(CatalogService service, long? expectedVersion, string actor,
        CancellationToken cancellationToken)
    {
        if (!await database.Billers.AnyAsync(row => row.Code == service.BillerCode, cancellationToken))
        {
            return CatalogWriteResult.Missing;
        }

        var definition = service.Definition;
        var row = await database.Services.SingleOrDefaultAsync(item =>
            item.BillerCode == service.BillerCode && item.Code == service.Code, cancellationToken);
        var failure = CheckVersion(row?.Version, expectedVersion);
        if (failure is not null)
        {
            return failure.Value;
        }

        var fields = JsonSerializer.Serialize(definition.Fields);
        if (row is null)
        {
            row = new ServiceRow
            {
                BillerCode = service.BillerCode,
                Code = service.Code,
                Name = definition.Name,
                InquiryMode = definition.InquiryMode,
                InputFields = fields
            };
            database.Services.Add(row);
        }

        row.Name = definition.Name;
        row.Active = definition.Active;
        row.InquiryMode = definition.InquiryMode;
        row.Minimum = definition.Minimum;
        row.Maximum = definition.Maximum;
        row.InputFields = fields;
        row.Version++;
        Audit(actor, $"{service.BillerCode}/{service.Code}", expectedVersion, service with { Version = row.Version });
        return await CommitAsync(cancellationToken);
    }

    private void Audit<T>(string actor, string subject, long? expectedVersion, T snapshot) =>
        database.CatalogAudit.Add(new CatalogAuditRow
        {
            Id = Guid.NewGuid(),
            Actor = actor,
            Subject = subject,
            Action = expectedVersion is null ? "create" : "update",
            Snapshot = JsonSerializer.Serialize(snapshot),
            OccurredAt = clock.GetUtcNow()
        });

    private async Task<CatalogWriteResult> CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return CatalogWriteResult.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            return CatalogWriteResult.Stale;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return CatalogWriteResult.Duplicate;
        }
    }

    private static CatalogWriteResult? CheckVersion(long? current, long? expected) =>
        (current, expected) switch
        {
            (null, null) => null,
            (null, _) => CatalogWriteResult.Missing,
            (_, null) => CatalogWriteResult.Duplicate,
            _ => current == expected ? null : CatalogWriteResult.Stale
        };
}
