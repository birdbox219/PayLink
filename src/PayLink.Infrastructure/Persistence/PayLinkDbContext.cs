using Microsoft.EntityFrameworkCore;

namespace PayLink.Infrastructure.Persistence;

public sealed class PayLinkDbContext(DbContextOptions<PayLinkDbContext> options) : DbContext(options)
{
    internal DbSet<BillerRow> Billers => Set<BillerRow>();
    internal DbSet<ServiceRow> Services => Set<ServiceRow>();
    internal DbSet<CatalogAuditRow> CatalogAudit => Set<CatalogAuditRow>();
    internal DbSet<CallbackInboxRow> CallbackInbox => Set<CallbackInboxRow>();
    internal DbSet<CallbackConflictRow> CallbackConflicts => Set<CallbackConflictRow>();
    internal DbSet<DeliveryDestinationRow> DeliveryDestinations => Set<DeliveryDestinationRow>();
    internal DbSet<NotificationDeliveryRow> NotificationDeliveries => Set<NotificationDeliveryRow>();
    internal DbSet<DeliveryAttemptRow> DeliveryAttempts => Set<DeliveryAttemptRow>();
    internal DbSet<OutboxMessageRow> OutboxMessages => Set<OutboxMessageRow>();
    internal DbSet<ConsumerInboxRow> ConsumerInbox => Set<ConsumerInboxRow>();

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

        var destinations = modelBuilder.Entity<DeliveryDestinationRow>();
        destinations.ToTable("delivery_destinations").HasKey(row => row.Id);
        destinations.HasIndex(row => new { row.UserId, row.Channel, row.AddressOrToken }).IsUnique();

        var deliveries = modelBuilder.Entity<NotificationDeliveryRow>();
        deliveries.ToTable("notification_deliveries").HasKey(row => row.Id);
        deliveries.HasIndex(row => new { row.EventId, row.Channel, row.DestinationKey }).IsUnique();
        deliveries.HasIndex(row => new { row.Status, row.NextRetryAt });
        deliveries.HasIndex(row => row.PaymentId);
        deliveries.HasOne<DeliveryDestinationRow>()
            .WithMany()
            .HasForeignKey(row => row.DestinationId)
            .OnDelete(DeleteBehavior.SetNull);

        var attempts = modelBuilder.Entity<DeliveryAttemptRow>();
        attempts.ToTable("delivery_attempts").HasKey(row => new { row.DeliveryId, row.AttemptNo });
        attempts.HasOne<NotificationDeliveryRow>()
            .WithMany()
            .HasForeignKey(row => row.DeliveryId)
            .OnDelete(DeleteBehavior.Cascade);

        var outbox = modelBuilder.Entity<OutboxMessageRow>();
        outbox.ToTable("outbox_messages").HasKey(row => row.EventId);
        outbox.Property(row => row.Payload).HasColumnType("jsonb");
        outbox.HasIndex(row => new { row.PublishedAt, row.LeaseUntil, row.NextAttemptAt, row.OccurredAt });
        outbox.HasIndex(row => row.ResourceRef);

        var inbox = modelBuilder.Entity<ConsumerInboxRow>();
        inbox.ToTable("consumer_inbox").HasKey(row => new { row.EventId, row.Consumer });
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

internal sealed class DeliveryDestinationRow
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public required string Channel { get; init; }
    public required string AddressOrToken { get; init; }
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class NotificationDeliveryRow
{
    public Guid Id { get; init; }
    public Guid EventId { get; init; }
    public Guid PaymentId { get; init; }
    public required string PaymentReference { get; init; }
    public Guid? DestinationId { get; init; }
    public required string Channel { get; init; }
    public required string DestinationKey { get; init; }
    public string? DestinationAddress { get; init; }
    public required string TemplateCode { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public required string Status { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class DeliveryAttemptRow
{
    public Guid DeliveryId { get; init; }
    public int AttemptNo { get; init; }
    public DateTimeOffset AttemptedAt { get; init; }
    public string? ProviderRef { get; init; }
    public required string Result { get; init; }
}

internal sealed class OutboxMessageRow
{
    public Guid EventId { get; init; }
    public required string Type { get; init; }
    public int Version { get; init; }
    public required string ResourceType { get; init; }
    public required string ResourceRef { get; init; }
    public required string CorrelationId { get; init; }
    public required string Payload { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public int PublishAttempts { get; set; }
    public string? LastError { get; set; }
}

internal sealed class ConsumerInboxRow
{
    public Guid EventId { get; init; }
    public required string Consumer { get; init; }
    public DateTimeOffset HandledAt { get; init; }
}
