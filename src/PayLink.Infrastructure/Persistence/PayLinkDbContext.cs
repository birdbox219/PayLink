using Microsoft.EntityFrameworkCore;

namespace PayLink.Infrastructure.Persistence;

public sealed class PayLinkDbContext(DbContextOptions<PayLinkDbContext> options) : DbContext(options)
{
    internal DbSet<BillerRow> Billers => Set<BillerRow>();
    internal DbSet<ServiceRow> Services => Set<ServiceRow>();
    internal DbSet<CatalogAuditRow> CatalogAudit => Set<CatalogAuditRow>();
    internal DbSet<CallbackInboxRow> CallbackInbox => Set<CallbackInboxRow>();
    internal DbSet<CallbackConflictRow> CallbackConflicts => Set<CallbackConflictRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var billers = modelBuilder.Entity<BillerRow>();
        billers.ToTable("billers").HasKey(row => row.Code);
        billers.Property(row => row.Version).IsConcurrencyToken();
        billers.HasData(
            new BillerRow { Code = "electroco", Name = "ElectroCo", Adapter = "ElectroCo", Active = true, Version = 1 },
            new BillerRow { Code = "aquaco", Name = "AquaCo", Adapter = "AquaCo", Active = true, Version = 1 },
            new BillerRow { Code = "topupnet", Name = "TopUpNet", Adapter = "TopUpNet", Active = true, Version = 1 });

        var services = modelBuilder.Entity<ServiceRow>();
        services.ToTable("biller_services").HasKey(row => new { row.BillerCode, row.Code });
        services.HasOne<BillerRow>().WithMany().HasForeignKey(row => row.BillerCode).OnDelete(DeleteBehavior.Restrict);
        services.Property(row => row.Minimum).HasPrecision(18, 2);
        services.Property(row => row.Maximum).HasPrecision(18, 2);
        services.Property(row => row.InputFields).HasColumnType("jsonb");
        services.Property(row => row.Version).IsConcurrencyToken();
        services.HasData(
            SeedService("electroco", "electricity", "Electricity bills", "live", "meter", "text"),
            SeedService("aquaco", "water", "Water bills", "live", "account", "text"),
            SeedService("topupnet", "mobile", "Mobile top-up", "declared", "phone", "phone"));

        var audit = modelBuilder.Entity<CatalogAuditRow>();
        audit.ToTable("catalog_audit").HasKey(row => row.Id);

        var callbacks = modelBuilder.Entity<CallbackInboxRow>();
        callbacks.ToTable("biller_callback_inbox").HasKey(row => new { row.BillerCode, row.EventId });
        var conflicts = modelBuilder.Entity<CallbackConflictRow>();
        conflicts.ToTable("biller_callback_conflicts").HasKey(row => new { row.BillerCode, row.EventId, row.Hash });
    }

    private static ServiceRow SeedService(string biller, string code, string name, string mode, string field, string type) =>
        new()
        {
            BillerCode = biller,
            Code = code,
            Name = name,
            InquiryMode = mode,
            Active = true,
            Minimum = 5m,
            Maximum = 10_000m,
            InputFields = System.Text.Json.JsonSerializer.Serialize(
                new[] { new PayLink.Domain.BillerCatalog.ServiceInputField(field, type, true) }),
            Version = 1
        };
}

internal sealed class BillerRow
{
    public required string Code { get; init; }
    public required string Name { get; set; }
    public required string Adapter { get; set; }
    public bool Active { get; set; }
    public long Version { get; set; }
}

internal sealed class ServiceRow
{
    public required string BillerCode { get; init; }
    public required string Code { get; init; }
    public required string Name { get; set; }
    public bool Active { get; set; }
    public required string InquiryMode { get; set; }
    public decimal Minimum { get; set; }
    public decimal Maximum { get; set; }
    public required string InputFields { get; set; }
    public long Version { get; set; }
}

internal sealed class CatalogAuditRow
{
    public Guid Id { get; init; }
    public required string Actor { get; init; }
    public required string Subject { get; init; }
    public required string Action { get; init; }
    public required string Snapshot { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
}

internal sealed class CallbackInboxRow
{
    public required string BillerCode { get; init; }
    public required string EventId { get; init; }
    public required string Evidence { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}

internal sealed class CallbackConflictRow
{
    public required string BillerCode { get; init; }
    public required string EventId { get; init; }
    public required string Hash { get; init; }
    public required string Evidence { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}
