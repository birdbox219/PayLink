using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Events;

namespace PayLink.Infrastructure.Persistence;

public sealed record AuditOrigin(string? Actor, string? Role, string? Correlation);

public sealed partial class PayLinkDbContext
{
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareAudit(Guid.TryParse(auditOrigin?.Actor, out var actor) && Users.Any(u => u.Id == actor) ? actor : null);
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var localActor = Guid.TryParse(auditOrigin?.Actor, out var actor)
            && await Users.AnyAsync(u => u.Id == actor, cancellationToken);
        PrepareAudit(localActor ? actor : null);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // Stage evidence before EF creates its command batch. No separate audit connection,
    // post-commit callback or best-effort retry can leave just the business change.
    private void PrepareAudit(Guid? localActor)
    {
        var changes = ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified).ToArray();
        var audits = changes.Select(e => e.Entity).OfType<AuditLogRow>().ToList();
        var correlation = auditOrigin?.Correlation ?? Guid.NewGuid().ToString("N");

        void Record(string type, string subject, string action, string? reason, object before, object after,
            string? actor = null, string? correlationId = null, DateTimeOffset? instant = null)
        {
            var origin = actor ?? auditOrigin?.Actor;
            var external = origin is null ? "reconciliation" : $"{auditOrigin?.Role ?? "admin"}:{origin}";
            var row = new AuditLogRow
            {
                Id = Guid.NewGuid(),
                AtUtc = instant ?? DateTimeOffset.UtcNow,
                ActorUserId = localActor,
                ActorJob = localActor.HasValue ? null : AuditMask.Reference(external),
                EntityType = type,
                EntityRef = AuditMask.Reference(subject),
                Action = action,
                Reason = reason,
                CorrelationId = correlationId ?? correlation,
                MaskedBefore = JsonSerializer.Serialize(before),
                MaskedAfter = JsonSerializer.Serialize(after)
            };
            audits.Add(row);
            AuditLogs.Add(row);
        }

        foreach (var entry in changes)
        {
            var added = entry.State == EntityState.Added;
            switch (entry.Entity)
            {
                case CatalogAuditRow catalog:
                    var item = changes.Single(e => e.Entity switch
                    {
                        BillerRow b => b.Code == catalog.Subject,
                        ServiceRow s => $"{s.BillerCode}/{s.Code}" == catalog.Subject,
                        _ => false
                    });
                    object previous = item.State == EntityState.Added ? new { } : new
                    {
                        active = item.OriginalValues["Active"],
                        version = item.OriginalValues["Version"]
                    };
                    Record(item.Entity is BillerRow ? "Biller" : "Service", catalog.Subject,
                        $"catalog_{catalog.Action}", null, previous,
                        new { active = item.CurrentValues["Active"], version = item.CurrentValues["Version"] },
                        catalog.Actor, instant: catalog.OccurredAt);
                    break;
                case ReconciliationRunRow run:
                    Record("SettlementRun", run.RunId, added ? "settlement_started" : "settlement_completed", null,
                        new { status = added ? null : entry.OriginalValues["Status"] },
                        new { status = run.Status, rowCount = run.PhysicalRowCount });
                    break;
                case ReconciliationDiscrepancyRow discrepancy:
                    Record("Discrepancy", discrepancy.ConflictKey,
                        added ? "discrepancy_opened" : discrepancy.ResolvedAtUtc.HasValue ? "discrepancy_resolved" : "discrepancy_updated",
                        discrepancy.ResolutionReason ?? discrepancy.Reason,
                        new { status = added ? null : entry.OriginalValues["Status"] },
                        new { status = discrepancy.Status });
                    break;
                case SettlementEvidenceLogRow evidence when added:
                    Record("SettlementEvidence", evidence.PaymentReference, "settlement_evidence_recorded", null,
                        new { }, new { status = evidence.Outcome }, instant: evidence.RecordedAtUtc);
                    break;
                case OutboxMessageRow message when added && message.Type == PaymentEventTypes.SettlementFileReady:
                    Record("SettlementFile", message.ResourceRef, "settlement_queued", null, new { },
                        new { status = "Queued" }, correlationId: message.CorrelationId, instant: message.OccurredAt);
                    break;
            }
        }

        var payments = changes.Select(e => e.Entity).OfType<PaymentRow>().ToDictionary(p => p.Id);
        foreach (var journal in changes.Select(e => e.Entity).OfType<JournalRow>())
        {
            var direct = audits.SingleOrDefault(a => a.EntityRef == journal.EventReference);
            var source = direct;
            if (source is null && journal.PaymentId is Guid id && payments.TryGetValue(id, out var payment))
                source = audits.FirstOrDefault(a => a.EntityType == "Payment" && a.EntityRef == payment.Reference);

            if (source is null)
                throw new InvalidOperationException("A financial posting requires an attributable audit event.");

            var link = direct ?? new AuditLogRow
            {
                Id = Guid.NewGuid(),
                ActorUserId = source.ActorUserId,
                ActorJob = source.ActorJob,
                AtUtc = journal.PostedAt,
                EntityType = "Journal",
                EntityRef = journal.EventReference,
                Action = "journal_posted",
                CorrelationId = source.CorrelationId,
                Reason = source.Reason,
                MaskedBefore = source.MaskedBefore
            };
            if (direct is null)
            {
                audits.Add(link);
                AuditLogs.Add(link);
            }

            var details = JsonSerializer.Deserialize<Dictionary<string, object>>(AuditMask.Changes(link.MaskedAfter))!;
            details["journalId"] = journal.Id;
            if (journal.PaymentId is Guid paymentId) details["paymentId"] = paymentId;
            if (journal.ReversesId is Guid originalId) details["reversesId"] = originalId;
            details["kind"] = journal.Kind;
            details["currency"] = journal.Currency;
            details["lineCount"] = changes.Count(e => e.Entity is LedgerEntryRow line && line.JournalId == journal.Id);
            link.MaskedAfter = JsonSerializer.Serialize(details);
        }

        foreach (var row in audits)
        {
            if (row.ActorUserId is null && string.IsNullOrWhiteSpace(row.ActorJob))
                throw new InvalidOperationException("Missing audit actor.");
            if (row.ActorJob is { } job) row.ActorJob = AuditMask.Actor(job);
            row.CorrelationId = AuditMask.Reference(string.IsNullOrWhiteSpace(row.CorrelationId) ? correlation : row.CorrelationId);
            row.Reason = AuditMask.Reason(row.Action, row.Reason);
            if (row.AtUtc == default || row.AtUtc.Offset != TimeSpan.Zero)
                throw new InvalidOperationException("Audit evidence must have a UTC instant.");
            row.MaskedBefore = AuditMask.Changes(row.MaskedBefore);
            row.MaskedAfter = AuditMask.Changes(row.MaskedAfter);
        }
    }
}
