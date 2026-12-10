using PayLink.Domain.BillerCatalog;

namespace PayLink.Application.BillerCatalog;

public sealed record CatalogBiller(string Code, string Name, string Adapter, bool Active, long Version);

public sealed record CatalogService(string BillerCode, string Code, ServiceDefinition Definition, long Version);

public interface IBillerCatalog
{
    Task<IReadOnlyList<CatalogBiller>> ListBillersAsync(bool includeDisabled, CancellationToken cancellationToken);
    Task<IReadOnlyList<CatalogService>?> ListServicesAsync(string biller, bool includeDisabled,
        CancellationToken cancellationToken);
    Task<CatalogWriteResult> SaveBillerAsync(CatalogBiller biller, long? expectedVersion, string actor,
        CancellationToken cancellationToken);
    Task<CatalogWriteResult> SaveServiceAsync(CatalogService service, long? expectedVersion, string actor,
        CancellationToken cancellationToken);
}

public enum CatalogWriteResult { Saved, Missing, Duplicate, Stale, InvalidAdapter }
