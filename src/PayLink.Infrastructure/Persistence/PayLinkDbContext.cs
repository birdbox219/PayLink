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
    internal DbSet<UserRow> Users => Set<UserRow>();
    internal DbSet<WalletRow> Wallets => Set<WalletRow>();
    internal DbSet<SessionFamilyRow> SessionFamilies => Set<SessionFamilyRow>();
    internal DbSet<SessionRow> Sessions => Set<SessionRow>();
    internal DbSet<KycRequestRow> KycRequests => Set<KycRequestRow>();
    internal DbSet<AuditLogRow> AuditLogs => Set<AuditLogRow>();
    internal DbSet<PostingAccountRow> PostingAccounts => Set<PostingAccountRow>();
    internal DbSet<JournalRow> Journals => Set<JournalRow>();
    internal DbSet<LedgerEntryRow> LedgerEntries => Set<LedgerEntryRow>();
    internal DbSet<PaymentRow> Payments => Set<PaymentRow>();
    internal DbSet<TopUpRow> TopUps => Set<TopUpRow>();
    internal DbSet<IdempotencyRecordRow> IdempotencyRecords => Set<IdempotencyRecordRow>();
    internal DbSet<AccountRestrictionRow> AccountRestrictions => Set<AccountRestrictionRow>();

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

        var users = modelBuilder.Entity<UserRow>();
        users.ToTable("users").HasKey(row => row.Id);
        users.Property(row => row.Name).HasMaxLength(120);
        users.Property(row => row.NormalizedPhone).HasMaxLength(16);
        users.Property(row => row.NormalizedEmail).HasMaxLength(254);
        users.Property(row => row.Role).HasMaxLength(32);
        users.Property(row => row.KycLevel).HasMaxLength(32);
        users.Property(row => row.Status).HasMaxLength(32);
        users.HasIndex(row => row.NormalizedPhone).IsUnique();
        users.HasIndex(row => row.NormalizedEmail).IsUnique();

        var wallets = modelBuilder.Entity<WalletRow>();
        wallets.ToTable("wallets").HasKey(row => row.Id);
        wallets.Property(row => row.Currency).HasColumnType("character(3)").HasMaxLength(3);
        wallets.HasIndex(row => new { row.OwnerId, row.Currency }).IsUnique();
        wallets.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.OwnerId)
            .OnDelete(DeleteBehavior.Restrict);

        var sessionFamilies = modelBuilder.Entity<SessionFamilyRow>();
        sessionFamilies.ToTable("session_families").HasKey(row => row.Id);
        sessionFamilies.Property(row => row.RevocationReason).HasMaxLength(64);
        sessionFamilies.Property(row => row.Version).IsConcurrencyToken();
        sessionFamilies.HasIndex(row => row.UserId);
        sessionFamilies.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        var sessions = modelBuilder.Entity<SessionRow>();
        sessions.ToTable("sessions").HasKey(row => row.Id);
        sessions.Property(row => row.RefreshHash).HasMaxLength(64);
        sessions.Property(row => row.Version).IsConcurrencyToken();
        sessions.HasIndex(row => row.RefreshHash).IsUnique();
        sessions.HasIndex(row => row.FamilyId);
        sessions.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.UserId)
            .OnDelete(DeleteBehavior.Restrict);
        sessions.HasOne<SessionFamilyRow>()
            .WithMany()
            .HasForeignKey(row => row.FamilyId)
            .OnDelete(DeleteBehavior.Restrict);

        var kycRequests = modelBuilder.Entity<KycRequestRow>();
        kycRequests.ToTable("kyc_requests").HasKey(row => row.Id);
        kycRequests.Property(row => row.EvidenceRef).HasMaxLength(200);
        kycRequests.Property(row => row.Decision).HasMaxLength(32);
        kycRequests.Property(row => row.Reason).HasMaxLength(500);
        kycRequests.Property(row => row.Version).IsConcurrencyToken();
        kycRequests.HasIndex(row => row.SubjectId)
            .IsUnique()
            .HasDatabaseName("IX_kyc_requests_SubjectId_Pending")
            .HasFilter("\"Decision\" = 'Pending'");
        kycRequests.HasIndex(row => new { row.Decision, row.CreatedAt, row.Id });
        kycRequests.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.SubjectId)
            .OnDelete(DeleteBehavior.Restrict);
        kycRequests.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.ReviewerId)
            .OnDelete(DeleteBehavior.Restrict);

        var auditLogs = modelBuilder.Entity<AuditLogRow>();
        auditLogs.ToTable("audit_logs").HasKey(row => row.Id);
        auditLogs.Property(row => row.ActorJob).HasMaxLength(64);
        auditLogs.Property(row => row.EntityType).HasMaxLength(64);
        auditLogs.Property(row => row.EntityRef).HasMaxLength(128);
        auditLogs.Property(row => row.CorrelationId).HasMaxLength(128);
        auditLogs.Property(row => row.Action).HasMaxLength(64);
        auditLogs.Property(row => row.Reason).HasMaxLength(500);
        auditLogs.Property(row => row.MaskedBefore).HasColumnType("jsonb");
        auditLogs.Property(row => row.MaskedAfter).HasColumnType("jsonb");
        auditLogs.HasIndex(row => new { row.EntityType, row.EntityRef });
        auditLogs.HasIndex(row => row.AtUtc);
        auditLogs.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict);

        var postingAccounts = modelBuilder.Entity<PostingAccountRow>();
        postingAccounts.ToTable("posting_accounts").HasKey(row => row.Id);
        postingAccounts.Property(row => row.Kind).HasMaxLength(32);
        postingAccounts.Property(row => row.Code).HasMaxLength(128);
        postingAccounts.Property(row => row.Currency).HasColumnType("character(3)").HasMaxLength(3);
        postingAccounts.HasIndex(row => row.Code).IsUnique();
        postingAccounts.HasIndex(row => new { row.WalletId, row.Kind });
        postingAccounts.HasOne<WalletRow>()
            .WithMany()
            .HasForeignKey(row => row.WalletId)
            .OnDelete(DeleteBehavior.Restrict);

        var journals = modelBuilder.Entity<JournalRow>();
        journals.ToTable("journals").HasKey(row => row.Id);
        journals.Property(row => row.EventReference).HasMaxLength(128);
        journals.Property(row => row.Kind).HasMaxLength(64);
        journals.Property(row => row.Currency).HasColumnType("character(3)").HasMaxLength(3);
        journals.HasIndex(row => row.EventReference).IsUnique();

        var ledgerEntries = modelBuilder.Entity<LedgerEntryRow>();
        ledgerEntries.ToTable("ledger_entries").HasKey(row => new { row.JournalId, row.LineNo });
        ledgerEntries.Property(row => row.SignedAmount).HasPrecision(18, 2);
        ledgerEntries.HasIndex(row => row.PostingAccountId);
        ledgerEntries.HasOne<JournalRow>()
            .WithMany()
            .HasForeignKey(row => row.JournalId)
            .OnDelete(DeleteBehavior.Restrict);
        ledgerEntries.HasOne<PostingAccountRow>()
            .WithMany()
            .HasForeignKey(row => row.PostingAccountId)
            .OnDelete(DeleteBehavior.Restrict);

        var payments = modelBuilder.Entity<PaymentRow>();
        payments.ToTable("payments").HasKey(row => row.Id);
        payments.Property(row => row.Reference).HasMaxLength(128);
        payments.Property(row => row.Channel).HasMaxLength(32);
        payments.Property(row => row.State).HasMaxLength(32);
        payments.Property(row => row.Version).IsConcurrencyToken();
        payments.Property(row => row.Principal).HasPrecision(18, 2);
        payments.Property(row => row.Fee).HasPrecision(18, 2);
        payments.Property(row => row.Total).HasPrecision(18, 2);
        payments.Property(row => row.Commission).HasPrecision(18, 2);
        payments.HasIndex(row => row.Reference).IsUnique();
        payments.HasIndex(row => new { row.FundingWalletId, row.BusinessDate });
        payments.HasIndex(row => new { row.PayerId, row.CreatedAt, row.Id });
        payments.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.PayerId)
            .OnDelete(DeleteBehavior.Restrict);
        payments.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.AgentId)
            .OnDelete(DeleteBehavior.Restrict);
        payments.HasOne<WalletRow>()
            .WithMany()
            .HasForeignKey(row => row.FundingWalletId)
            .OnDelete(DeleteBehavior.Restrict);

        var topUps = modelBuilder.Entity<TopUpRow>();
        topUps.ToTable("top_ups").HasKey(row => row.Id);
        topUps.Property(row => row.Reference).HasMaxLength(64);
        topUps.Property(row => row.Method).HasMaxLength(32);
        topUps.Property(row => row.Amount).HasPrecision(18, 2);
        topUps.Property(row => row.Currency).HasColumnType("character(3)").HasMaxLength(3);
        topUps.Property(row => row.Status).HasMaxLength(32);
        topUps.Property(row => row.GatewayRef).HasMaxLength(128);
        topUps.HasIndex(row => row.Reference).IsUnique();
        topUps.HasIndex(row => row.GatewayRef)
            .IsUnique()
            .HasFilter("\"GatewayRef\" IS NOT NULL");
        topUps.HasIndex(row => row.JournalId)
            .IsUnique()
            .HasFilter("\"JournalId\" IS NOT NULL");
        topUps.HasOne<WalletRow>()
            .WithMany()
            .HasForeignKey(row => row.TargetWalletId)
            .OnDelete(DeleteBehavior.Restrict);
        topUps.HasOne<WalletRow>()
            .WithMany()
            .HasForeignKey(row => row.SourceFloatId)
            .OnDelete(DeleteBehavior.Restrict);
        topUps.HasOne<JournalRow>()
            .WithMany()
            .HasForeignKey(row => row.JournalId)
            .OnDelete(DeleteBehavior.Restrict);

        var idempotency = modelBuilder.Entity<IdempotencyRecordRow>();
        idempotency.ToTable("idempotency_records").HasKey(row => row.Id);
        idempotency.Property(row => row.Operation).HasMaxLength(64);
        idempotency.Property(row => row.Key).HasMaxLength(128);
        idempotency.Property(row => row.IntentHash).HasMaxLength(64);
        idempotency.Property(row => row.ResourceRef).HasMaxLength(128);
        idempotency.Property(row => row.ResponseBody).HasColumnType("jsonb");
        idempotency.HasIndex(row => new { row.ActorId, row.Operation, row.Key }).IsUnique();
        idempotency.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.ActorId)
            .OnDelete(DeleteBehavior.Restrict);

        var restrictions = modelBuilder.Entity<AccountRestrictionRow>();
        restrictions.ToTable("account_restrictions").HasKey(row => row.Id);
        restrictions.Property(row => row.Type).HasMaxLength(32);
        restrictions.Property(row => row.Reason).HasMaxLength(500);
        restrictions.HasIndex(row => new { row.UserId, row.ClearedAt, row.EndAt });
        restrictions.HasOne<UserRow>()
            .WithMany()
            .HasForeignKey(row => row.UserId)
            .OnDelete(DeleteBehavior.Restrict);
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

internal sealed class UserRow
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string NormalizedPhone { get; init; }
    public required string NormalizedEmail { get; init; }
    public required string PasswordHash { get; init; }
    public required string Role { get; init; }
    public required string KycLevel { get; set; }
    public required string Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class WalletRow
{
    public Guid Id { get; init; }
    public Guid OwnerId { get; init; }
    public required string Currency { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class SessionFamilyRow
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
    public long Version { get; set; }
}

internal sealed class SessionRow
{
    public Guid Id { get; init; }
    public Guid FamilyId { get; init; }
    public Guid UserId { get; init; }
    public required string RefreshHash { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RetiredAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedBySessionId { get; set; }
    public long Version { get; set; }
}

internal sealed class KycRequestRow
{
    public Guid Id { get; init; }
    public Guid SubjectId { get; init; }
    public Guid? ReviewerId { get; set; }
    public required string EvidenceRef { get; init; }
    public required string Decision { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public long Version { get; set; }
}

internal sealed class AuditLogRow
{
    public Guid Id { get; init; }
    public Guid? ActorUserId { get; init; }
    public string? ActorJob { get; init; }
    public required string EntityType { get; init; }
    public required string EntityRef { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset AtUtc { get; init; }
    public required string Action { get; init; }
    public string? Reason { get; init; }
    public string? MaskedBefore { get; init; }
    public string? MaskedAfter { get; init; }
}

internal sealed class PostingAccountRow
{
    public Guid Id { get; init; }
    public Guid? WalletId { get; init; }
    public required string Kind { get; init; }
    public required string Code { get; init; }
    public required string Currency { get; init; }
}

internal sealed class JournalRow
{
    public Guid Id { get; init; }
    public required string EventReference { get; init; }
    public required string Kind { get; init; }
    public Guid? PaymentId { get; init; }
    public Guid? ReversesId { get; init; }
    public required string Currency { get; init; }
    public DateTimeOffset PostedAt { get; init; }
}

internal sealed class LedgerEntryRow
{
    public Guid JournalId { get; init; }
    public int LineNo { get; init; }
    public Guid PostingAccountId { get; init; }
    public decimal SignedAmount { get; init; }
}

internal sealed class PaymentRow
{
    public Guid Id { get; init; }
    public required string Reference { get; init; }
    public Guid PayerId { get; init; }
    public Guid? AgentId { get; init; }
    public Guid FundingWalletId { get; init; }
    public required string Channel { get; init; }
    public required string State { get; set; }
    public long Version { get; set; }
    public DateOnly BusinessDate { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public decimal Principal { get; init; }
    public decimal Fee { get; init; }
    public decimal Total { get; init; }
    public decimal Commission { get; init; }
}

internal sealed class TopUpRow
{
    public Guid Id { get; init; }
    public required string Reference { get; init; }
    public Guid TargetWalletId { get; init; }
    public Guid? SourceFloatId { get; init; }
    public required string Method { get; init; }
    public decimal Amount { get; init; }
    public required string Currency { get; init; }
    public required string Status { get; init; }
    public string? GatewayRef { get; init; }
    public Guid? JournalId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class IdempotencyRecordRow
{
    public Guid Id { get; init; }
    public Guid ActorId { get; init; }
    public required string Operation { get; init; }
    public required string Key { get; init; }
    public required string IntentHash { get; init; }
    public string? ResourceRef { get; init; }
    public int ResponseStatus { get; init; }
    public required string ResponseBody { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class AccountRestrictionRow
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public required string Type { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset? EndAt { get; init; }
    public DateTimeOffset? ClearedAt { get; init; }
}
