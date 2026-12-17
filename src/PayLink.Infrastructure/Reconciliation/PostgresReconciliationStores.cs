using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Events;
using PayLink.Application.Reconciliation;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Reconciliation;

public sealed class PostgresReconciliationStores(
    PayLinkDbContext database,
    IOutboxWriter outboxWriter,
    TimeProvider clock)
    : IPaymentSettlementStore, ISettlementRunStore, IPaymentAbsenceQuery, IDiscrepancyCaseStore, IReconciliationConsumerInbox
{
    public async Task<PaymentForSettlement?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);

        if (row is null)
        {
            return null;
        }

        return new PaymentForSettlement(
            PaymentReference: row.Reference,
            BillerCode: row.BillerCode ?? string.Empty,
            Principal: row.Principal,
            Currency: row.Currency.Trim(),
            State: Enum.Parse<PaymentSettlementState>(row.State),
            ExternalReference: row.ExternalReference,
            Version: row.Version,
            StateEvidenceSummary: row.FailureReason);
    }

    public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default) =>
        database.SettlementEvidenceLogs.AsNoTracking().AnyAsync(row =>
            row.BillerCode == evidence.BillerCode &&
            row.FileId == evidence.FileId &&
            row.RowNumber == evidence.RowNumber &&
            row.PaymentReference == evidence.PaymentReference &&
            row.IsDefinitiveAbsence == evidence.IsDefinitiveAbsence,
            cancellationToken);

    public async Task<bool> ApplyCaptureAsync(
        PaymentForSettlement current,
        SettlementEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {current.PaymentReference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || row.Version != current.Version
            || (row.State != nameof(PaymentStateKind.SentToBiller) && row.State != nameof(PaymentStateKind.Unknown)))
        {
            return false;
        }

        await PostgresLedgerHelper.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var now = clock.GetUtcNow();
        var evidenceRef = $"{evidence.FileId}:{evidence.RowNumber}";
        var domainPayment = await PostgresLedgerHelper.RehydratePaymentAsync(database, row, cancellationToken);
        var commission = domainPayment.Channel == PaymentChannel.RetailAgent
            ? decimal.Round(domainPayment.Fee * 0.40m, 2, MidpointRounding.AwayFromZero)
            : 0.00m;

        domainPayment.Complete(evidence.ExternalReference, evidenceRef, commission, now);

        var previousState = row.State;
        row.State = domainPayment.StateKind.ToString();
        row.Version = domainPayment.Version;
        row.Commission = domainPayment.Commission;
        if (!string.IsNullOrWhiteSpace(evidence.ExternalReference))
        {
            row.ExternalReference = evidence.ExternalReference.Trim();
        }

        await PostgresLedgerHelper.AppendTransitionsAsync(database, row.Reference, domainPayment.Transitions, cancellationToken);

        var currency = row.Currency.Trim();
        var (availableAccount, heldAccount) = await PostgresLedgerHelper.EnsureWalletAccountsAsync(
            database, row.FundingWalletId, currency, cancellationToken);
        var billerPayable = await PostgresLedgerHelper.EnsureSystemAccountAsync(
            database, "BillerPayable", $"system:biller-payable:{row.BillerCode}", currency, cancellationToken);
        var feeIncome = await PostgresLedgerHelper.EnsureSystemAccountAsync(
            database, "FeeIncome", "system:fee-income", currency, cancellationToken);

        var lines = new List<PostgresLedgerHelper.JournalPostingLine>
        {
            new(heldAccount.Id, -row.Total),
            new(billerPayable.Id, row.Principal)
        };
        if (row.Fee > 0m)
        {
            lines.Add(new(feeIncome.Id, row.Fee));
        }

        if (row.Commission > 0m)
        {
            var commissionExpense = await PostgresLedgerHelper.EnsureSystemAccountAsync(
                database, "CommissionExpense", "system:commission-expense", currency, cancellationToken);
            lines.Add(new(commissionExpense.Id, -row.Commission));
            lines.Add(new(availableAccount.Id, row.Commission));
            await PostgresRefundPosting.RecoverAsync(database, row.FundingWalletId, row.Commission,
                $"CAP-{row.Reference}", now, cancellationToken);
        }

        PostgresLedgerHelper.StageBalancedJournal(
            database,
            eventReference: $"CAP-{row.Reference}",
            kind: "Capture",
            paymentId: row.Id,
            reversesId: null,
            currency: currency,
            postedAtUtc: now,
            lines: lines);

        AddEvidenceRowIfNotTracked(evidence, now);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "reconciliation",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidenceRef,
            AtUtc = now,
            Action = "payment_settled_completed",
            Reason = "Settlement evidence confirmed completion.",
            MaskedBefore = JsonSerializer.Serialize(new { state = previousState }),
            MaskedAfter = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.Completed), externalReference = row.ExternalReference })
        });

        PostgresLedgerHelper.StageCompletedOutboxEvent(database, outboxWriter, row, now, evidenceRef);

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ApplyFailureAndReleaseAsync(
        PaymentForSettlement current,
        SettlementEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {current.PaymentReference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || row.Version != current.Version
            || (row.State != nameof(PaymentStateKind.SentToBiller) && row.State != nameof(PaymentStateKind.Unknown)))
        {
            return false;
        }

        await PostgresLedgerHelper.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var now = clock.GetUtcNow();
        var evidenceRef = evidence.IsDefinitiveAbsence
            ? $"{evidence.FileId}:absence"
            : $"{evidence.FileId}:{evidence.RowNumber}";
        var releaseRef = $"REL-{row.Reference}";
        var reason = evidence.IsDefinitiveAbsence
            ? "Definitive absence in complete settlement file."
            : "Settlement evidence confirmed biller refusal.";

        var domainPayment = await PostgresLedgerHelper.RehydratePaymentAsync(database, row, cancellationToken);
        domainPayment.FailAndRelease(reason, evidenceRef, releaseRef, now);

        var previousState = row.State;
        row.State = domainPayment.StateKind.ToString();
        row.Version = domainPayment.Version;
        row.Commission = 0.00m;
        row.FailureReason = reason;

        await PostgresLedgerHelper.AppendTransitionsAsync(database, row.Reference, domainPayment.Transitions, cancellationToken);

        var currency = row.Currency.Trim();
        var (availableAccount, heldAccount) = await PostgresLedgerHelper.EnsureWalletAccountsAsync(
            database, row.FundingWalletId, currency, cancellationToken);

        var holdJournalId = await database.Journals.AsNoTracking()
            .Where(j => j.EventReference == $"HOLD-{row.Reference}")
            .Select(j => (Guid?)j.Id)
            .SingleOrDefaultAsync(cancellationToken);

        PostgresLedgerHelper.StageBalancedJournal(
            database,
            eventReference: releaseRef,
            kind: "Release",
            paymentId: row.Id,
            reversesId: holdJournalId,
            currency: currency,
            postedAtUtc: now,
            lines:
            [
                new(heldAccount.Id, -row.Total),
                new(availableAccount.Id, row.Total)
            ]);

        AddEvidenceRowIfNotTracked(evidence, now);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "reconciliation",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidenceRef,
            AtUtc = now,
            Action = "payment_settled_refunded",
            Reason = reason,
            MaskedBefore = JsonSerializer.Serialize(new { state = previousState }),
            MaskedAfter = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.Refunded), releaseRef })
        });

        PostgresLedgerHelper.StageFailedOutboxEvent(database, outboxWriter, row, reason, now, evidenceRef);

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var existing = await database.ReconciliationDiscrepancies
            .SingleOrDefaultAsync(item => item.ConflictKey == discrepancy.ConflictKey, cancellationToken);

        if (existing is null)
        {
            database.ReconciliationDiscrepancies.Add(new ReconciliationDiscrepancyRow
            {
                ConflictKey = discrepancy.ConflictKey,
                ConflictType = discrepancy.ConflictType,
                BillerCode = discrepancy.BillerCode,
                PaymentReference = discrepancy.PaymentReference,
                Reason = discrepancy.Reason,
                Status = nameof(DiscrepancyResolutionDisposition.Open),
                EvidenceSourcesJson = JsonSerializer.Serialize(new[] { discrepancy.SourceReference }),
                OpenedAtUtc = now
            });
        }
        else
        {
            var sources = JsonSerializer.Deserialize<List<string>>(existing.EvidenceSourcesJson) ?? [];
            if (!sources.Contains(discrepancy.SourceReference, StringComparer.Ordinal))
            {
                sources.Add(discrepancy.SourceReference);
                existing.EvidenceSourcesJson = JsonSerializer.Serialize(sources);
            }
        }

        AddEvidenceRowIfNotTracked(discrepancy.Evidence, now);

        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.ChangeTracker.Clear();
        }
    }

    public async Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
    {
        if (await HasEvidenceAsync(evidence, cancellationToken))
        {
            return;
        }

        AddEvidenceRowIfNotTracked(evidence, clock.GetUtcNow());
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.ChangeTracker.Clear();
        }
    }

    public async Task<SettlementRunStart> BeginAsync(
        string billerCode,
        string fileId,
        string sha256Digest,
        CancellationToken cancellationToken = default)
    {
        var existing = await database.ReconciliationRuns.AsNoTracking()
            .SingleOrDefaultAsync(row => row.BillerCode == billerCode && row.FileId == fileId, cancellationToken);

        if (existing is not null)
        {
            if (!string.Equals(existing.Sha256Digest, sha256Digest, StringComparison.OrdinalIgnoreCase))
            {
                return new SettlementRunStart(SettlementRunDisposition.FileIdentityConflict, existing.RunId);
            }

            if (existing.Status == "Completed")
            {
                return new SettlementRunStart(
                    SettlementRunDisposition.AlreadyCompleted,
                    existing.RunId,
                    MapRunSummary(existing));
            }

            return new SettlementRunStart(SettlementRunDisposition.Resumed, existing.RunId);
        }

        var runId = $"RUN-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        database.ReconciliationRuns.Add(new ReconciliationRunRow
        {
            BillerCode = billerCode,
            FileId = fileId,
            RunId = runId,
            Sha256Digest = sha256Digest,
            Status = "Started",
            StartedAtUtc = clock.GetUtcNow()
        });

        await database.SaveChangesAsync(cancellationToken);
        return new SettlementRunStart(SettlementRunDisposition.Started, runId);
    }

    public async Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationRuns
            .SingleAsync(item => item.BillerCode == summary.BillerCode && item.FileId == summary.FileId, cancellationToken);

        row.Status = "Completed";
        row.PhysicalRowCount = summary.PhysicalRowCount;
        row.UniquePaymentCount = summary.UniquePaymentCount;
        row.AppliedCount = summary.AppliedCount;
        row.DuplicateCount = summary.DuplicateCount;
        row.DiscrepancyCount = summary.DiscrepancyCount;
        row.MissingLocalPaymentCount = summary.MissingLocalPaymentCount;
        row.DefinitiveAbsenceCount = summary.DefinitiveAbsenceCount;
        row.CompletedAtUtc = clock.GetUtcNow();

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<SettlementRunSummary?> FindRunByIdAsync(string runId, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationRuns.AsNoTracking()
            .SingleOrDefaultAsync(item => item.RunId == runId, cancellationToken);

        return row is null ? null : MapRunSummary(row);
    }

    public async Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(
        string billerCode,
        DateTimeOffset coveredFrom,
        DateTimeOffset coveredUntil,
        IReadOnlySet<string> includedPaymentReferences,
        CancellationToken cancellationToken = default)
    {
        var candidates = await database.Payments.AsNoTracking()
            .Where(row => row.BillerCode == billerCode
                && (row.State == nameof(PaymentStateKind.SentToBiller) || row.State == nameof(PaymentStateKind.Unknown))
                && row.CreatedAt >= coveredFrom
                && row.CreatedAt <= coveredUntil)
            .ToListAsync(cancellationToken);

        return candidates
            .Where(row => !includedPaymentReferences.Contains(row.Reference))
            .Select(row => new PaymentForSettlement(
                PaymentReference: row.Reference,
                BillerCode: row.BillerCode ?? string.Empty,
                Principal: row.Principal,
                Currency: row.Currency.Trim(),
                State: Enum.Parse<PaymentSettlementState>(row.State),
                ExternalReference: row.ExternalReference,
                Version: row.Version,
                StateEvidenceSummary: row.FailureReason))
            .ToArray();
    }

    public async Task<IReadOnlyList<DiscrepancyCase>> ListAsync(
        DiscrepancyResolutionDisposition? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = database.ReconciliationDiscrepancies.AsNoTracking();
        if (status is not null)
        {
            var statusName = status.Value.ToString();
            query = query.Where(row => row.Status == statusName);
        }

        var rows = await query
            .OrderByDescending(row => row.OpenedAtUtc)
            .Take(100)
            .ToListAsync(cancellationToken);

        return rows.Select(MapDiscrepancy).ToArray();
    }

    public async Task<DiscrepancyCase?> FindAsync(string conflictKey, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationDiscrepancies.AsNoTracking()
            .SingleOrDefaultAsync(item => item.ConflictKey == conflictKey, cancellationToken);

        return row is null ? null : MapDiscrepancy(row);
    }

    public async Task SaveAsync(DiscrepancyCase discrepancy, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationDiscrepancies
            .SingleOrDefaultAsync(item => item.ConflictKey == discrepancy.ConflictKey, cancellationToken);

        if (row is null)
        {
            database.ReconciliationDiscrepancies.Add(new ReconciliationDiscrepancyRow
            {
                ConflictKey = discrepancy.ConflictKey,
                ConflictType = discrepancy.ConflictType,
                BillerCode = discrepancy.BillerCode,
                PaymentReference = discrepancy.PaymentReference,
                Reason = discrepancy.Reason,
                Status = discrepancy.Status.ToString(),
                EvidenceSourcesJson = JsonSerializer.Serialize(discrepancy.EvidenceSources),
                AssigneeActorId = discrepancy.AssigneeActorId,
                ResolutionReason = discrepancy.ResolutionReason,
                OpenedAtUtc = discrepancy.OpenedAtUtc,
                ResolvedAtUtc = discrepancy.ResolvedAtUtc
            });
        }
        else
        {
            row.Status = discrepancy.Status.ToString();
            row.EvidenceSourcesJson = JsonSerializer.Serialize(discrepancy.EvidenceSources);
            row.AssigneeActorId = discrepancy.AssigneeActorId;
            row.ResolutionReason = discrepancy.ResolutionReason;
            row.ResolvedAtUtc = discrepancy.ResolvedAtUtc;
        }

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> TryBeginEventAsync(string consumerName, string eventId, CancellationToken cancellationToken = default)
    {
        var guidId = Guid.TryParse(eventId, out var parsed)
            ? parsed
            : new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(eventId)));

        var exists = await database.ConsumerInbox.AsNoTracking()
            .AnyAsync(row => row.EventId == guidId && row.Consumer == consumerName, cancellationToken);
        return !exists;
    }

    public async Task MarkCompletedAsync(string consumerName, string eventId, CancellationToken cancellationToken = default)
    {
        var guidId = Guid.TryParse(eventId, out var parsed)
            ? parsed
            : new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(eventId)));

        database.ConsumerInbox.Add(new ConsumerInboxRow
        {
            EventId = guidId,
            Consumer = consumerName,
            HandledAt = clock.GetUtcNow()
        });

        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.ChangeTracker.Clear();
        }
    }

    private void AddEvidenceRowIfNotTracked(SettlementEvidence evidence, DateTimeOffset nowUtc)
    {
        database.SettlementEvidenceLogs.Add(new SettlementEvidenceLogRow
        {
            BillerCode = evidence.BillerCode,
            FileId = evidence.FileId,
            RowNumber = evidence.RowNumber,
            PaymentReference = evidence.PaymentReference,
            IsDefinitiveAbsence = evidence.IsDefinitiveAbsence,
            ExternalReference = evidence.ExternalReference,
            Principal = evidence.Principal,
            Currency = evidence.Currency,
            Outcome = evidence.Outcome.ToString(),
            RecordedAtUtc = nowUtc
        });
    }

    private static SettlementRunSummary MapRunSummary(ReconciliationRunRow row) =>
        new(
            row.RunId,
            row.BillerCode,
            row.FileId,
            row.Sha256Digest,
            row.PhysicalRowCount,
            row.UniquePaymentCount,
            row.AppliedCount,
            row.DuplicateCount,
            row.DiscrepancyCount,
            row.MissingLocalPaymentCount,
            row.DefinitiveAbsenceCount);

    private static DiscrepancyCase MapDiscrepancy(ReconciliationDiscrepancyRow row) =>
        new(
            row.ConflictKey,
            row.ConflictType,
            row.BillerCode,
            row.PaymentReference,
            row.Reason,
            Enum.Parse<DiscrepancyResolutionDisposition>(row.Status),
            JsonSerializer.Deserialize<string[]>(row.EvidenceSourcesJson) ?? [],
            row.AssigneeActorId,
            row.ResolutionReason,
            row.OpenedAtUtc,
            row.ResolvedAtUtc);
}
