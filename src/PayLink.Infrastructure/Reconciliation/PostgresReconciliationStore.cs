using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Events;
using PayLink.Application.Payments;
using PayLink.Application.Reconciliation;
using PayLink.Domain.Accounts;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Reconciliation;

public sealed class PostgresReconciliationStore(
    PayLinkDbContext database,
    IOutboxWriter outbox,
    TimeProvider clock)
    : IPaymentSettlementStore,
      ISettlementRunStore,
      IPaymentAbsenceQuery,
      IDiscrepancyCaseStore,
      IReconciliationConsumerInbox,
      IPaymentTimelineReader,
      IDisputeCaseStore,
      IPaymentCompensationPort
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
            row.Reference,
            row.BillerCode,
            row.Principal,
            CurrencyCodes.Egp,
            Enum.Parse<PaymentSettlementState>(row.State),
            row.ExternalReference,
            row.Version,
            null,
            row.FailureReason);
    }

    public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
    {
        var key = BuildEvidenceKey(evidence);
        return database.SettlementEvidence.AsNoTracking()
            .AnyAsync(row => row.EvidenceKey == key, cancellationToken);
    }

    public async Task<bool> ApplyCaptureAsync(
        PaymentForSettlement current,
        SettlementEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, current.PaymentReference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == current.PaymentReference, cancellationToken);
        if (row is null || row.Version != current.Version || row.State is not (nameof(PaymentStateKind.SentToBiller) or nameof(PaymentStateKind.Unknown)))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        await PostgresPaymentLedgerHelpers.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var channel = Enum.Parse<PaymentChannel>(row.Channel);
        var commission = channel == PaymentChannel.RetailAgent && row.Fee > 0m
            ? decimal.Round(row.Fee * 0.40m, 2, MidpointRounding.AwayFromZero)
            : 0.00m;

        var previousState = row.State;
        row.State = nameof(PaymentStateKind.Completed);
        row.Version++;
        row.ExternalReference = evidence.ExternalReference ?? row.ExternalReference;
        row.Commission = commission;

        var hold = await database.Holds.SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (hold is not null)
        {
            hold.Status = "Captured";
            hold.CapturedAt = now;
        }

        var exposureRes = await database.DailyExposureReservations
            .SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (exposureRes is not null && exposureRes.Status == "Reserved")
        {
            exposureRes.Status = "Consumed";
            var bucket = await database.DailyExposureBuckets
                .SingleOrDefaultAsync(item => item.UserId == row.PayerId && item.BusinessDate == row.BusinessDate, cancellationToken);
            if (bucket is not null)
            {
                bucket.ReservedAmount = Math.Max(0m, bucket.ReservedAmount - row.Total);
                bucket.ConsumedAmount += row.Total;
                bucket.UpdatedAt = now;
            }
        }

        var lines = new List<(Guid?, string, string, decimal)>
        {
            (row.FundingWalletId, WalletTopUpPolicy.HeldKind, PostgresPaymentLedgerHelpers.HeldCode(row.FundingWalletId), -row.Total),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.BillerPayableCode(row.BillerCode), row.Principal),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.FeeIncomeCode, row.Fee)
        };
        if (commission > 0m)
        {
            lines.Add((null, "SystemAccount", PostgresPaymentLedgerHelpers.CommissionExpenseCode, -commission));
            lines.Add((row.FundingWalletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(row.FundingWalletId), commission));
        }

        await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
            database,
            $"CAP-{row.Reference}",
            "PaymentCapture",
            row.Id,
            reversesId: null,
            now,
            lines,
            cancellationToken);

        var seq = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentId == row.Id, cancellationToken) + 1;
        database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
        {
            PaymentId = row.Id,
            Sequence = seq,
            FromState = previousState,
            ToState = nameof(PaymentStateKind.Completed),
            EvidenceRef = $"{evidence.FileId}:{evidence.RowNumber}",
            Reason = "Settlement evidence confirmed paid.",
            AtUtc = now
        });

        AddEvidenceRow(evidence, now);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "reconciliation",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidence.FileId,
            AtUtc = now,
            Action = "payment_settled_completed",
            Reason = $"{evidence.FileId}:{evidence.RowNumber}",
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { state = row.State, externalReference = row.ExternalReference })
        });

        var billerDisplay = await PostgresPaymentLedgerHelpers.ResolveBillerDisplayNameAsync(
            database, row.BillerCode, row.ServiceCode, cancellationToken);
        PostgresPaymentLedgerHelpers.StageCompletedOutbox(outbox, row, billerDisplay, now);

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ApplyFailureAndReleaseAsync(
        PaymentForSettlement current,
        SettlementEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, current.PaymentReference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == current.PaymentReference, cancellationToken);
        if (row is null || row.Version != current.Version || row.State is not (nameof(PaymentStateKind.SentToBiller) or nameof(PaymentStateKind.Unknown)))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        await PostgresPaymentLedgerHelpers.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var previousState = row.State;
        var reason = evidence.IsDefinitiveAbsence
            ? "Confirmed absent in final exhaustive settlement file."
            : "Settlement evidence confirmed payment refused.";

        row.State = nameof(PaymentStateKind.Refunded);
        row.Version += 2;
        row.FailureReason = reason;
        row.Commission = 0.00m;

        var hold = await database.Holds.SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (hold is not null)
        {
            hold.Status = "Released";
            hold.ReleasedAt = now;
        }

        var exposureRes = await database.DailyExposureReservations
            .SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (exposureRes is not null && exposureRes.Status == "Reserved")
        {
            exposureRes.Status = "Released";
            exposureRes.ReleasedAt = now;
            var bucket = await database.DailyExposureBuckets
                .SingleOrDefaultAsync(item => item.UserId == row.PayerId && item.BusinessDate == row.BusinessDate, cancellationToken);
            if (bucket is not null)
            {
                bucket.ReservedAmount = Math.Max(0m, bucket.ReservedAmount - row.Total);
                bucket.UpdatedAt = now;
            }
        }

        await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
            database,
            $"REL-{row.Reference}",
            "PaymentHoldRelease",
            row.Id,
            reversesId: null,
            now,
            [
                (row.FundingWalletId, WalletTopUpPolicy.HeldKind, PostgresPaymentLedgerHelpers.HeldCode(row.FundingWalletId), -row.Total),
                (row.FundingWalletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(row.FundingWalletId), row.Total)
            ],
            cancellationToken);

        var seq = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentId == row.Id, cancellationToken);
        database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
        {
            PaymentId = row.Id,
            Sequence = seq + 1,
            FromState = previousState,
            ToState = nameof(PaymentStateKind.Failed),
            EvidenceRef = $"{evidence.FileId}:{evidence.RowNumber}",
            Reason = reason,
            AtUtc = now
        });
        database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
        {
            PaymentId = row.Id,
            Sequence = seq + 2,
            FromState = nameof(PaymentStateKind.Failed),
            ToState = nameof(PaymentStateKind.Refunded),
            EvidenceRef = $"REL-{row.Reference}",
            Reason = "Released full hold to funding wallet.",
            AtUtc = now
        });

        AddEvidenceRow(evidence, now);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "reconciliation",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidence.FileId,
            AtUtc = now,
            Action = "payment_settled_released",
            Reason = reason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { state = row.State })
        });

        var billerDisplay = await PostgresPaymentLedgerHelpers.ResolveBillerDisplayNameAsync(
            database, row.BillerCode, row.ServiceCode, cancellationToken);
        PostgresPaymentLedgerHelpers.StageFailedOutbox(outbox, row, billerDisplay, reason, now);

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
                Status = DiscrepancyResolutionDisposition.Open.ToString(),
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

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
    {
        var key = BuildEvidenceKey(evidence);
        if (await database.SettlementEvidence.AsNoTracking().AnyAsync(row => row.EvidenceKey == key, cancellationToken))
        {
            return;
        }

        AddEvidenceRow(evidence, clock.GetUtcNow());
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

            if (existing.Status == "Completed" && existing.SummaryJson is not null)
            {
                var summary = JsonSerializer.Deserialize<SettlementRunSummary>(existing.SummaryJson);
                return new SettlementRunStart(SettlementRunDisposition.AlreadyCompleted, existing.RunId, summary);
            }

            return new SettlementRunStart(SettlementRunDisposition.Resumed, existing.RunId);
        }

        var runId = $"REC-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        database.ReconciliationRuns.Add(new ReconciliationRunRow
        {
            RunId = runId,
            BillerCode = billerCode,
            FileId = fileId,
            Sha256Digest = sha256Digest,
            Status = "Running",
            CreatedAt = clock.GetUtcNow()
        });
        await database.SaveChangesAsync(cancellationToken);
        return new SettlementRunStart(SettlementRunDisposition.Started, runId);
    }

    public async Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationRuns
            .SingleAsync(item => item.RunId == summary.RunId, cancellationToken);
        row.Status = "Completed";
        row.SummaryJson = JsonSerializer.Serialize(summary);
        row.CompletedAt = clock.GetUtcNow();
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<SettlementRunSummary?> GetRunSummaryAsync(string runId, CancellationToken cancellationToken = default)
    {
        var row = await database.ReconciliationRuns.AsNoTracking()
            .SingleOrDefaultAsync(item => item.RunId == runId, cancellationToken);
        return row?.SummaryJson is null ? null : JsonSerializer.Deserialize<SettlementRunSummary>(row.SummaryJson);
    }

    public async Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(
        string billerCode,
        DateTimeOffset coveredFrom,
        DateTimeOffset coveredUntil,
        IReadOnlySet<string> includedPaymentReferences,
        CancellationToken cancellationToken = default)
    {
        var candidates = await database.Payments.AsNoTracking()
            .Where(row =>
                row.BillerCode == billerCode &&
                row.CreatedAt >= coveredFrom &&
                row.CreatedAt <= coveredUntil &&
                (row.State == nameof(PaymentStateKind.SentToBiller) || row.State == nameof(PaymentStateKind.Unknown)))
            .ToListAsync(cancellationToken);

        return candidates
            .Where(row => !includedPaymentReferences.Contains(row.Reference))
            .Select(row => new PaymentForSettlement(
                row.Reference,
                row.BillerCode,
                row.Principal,
                CurrencyCodes.Egp,
                Enum.Parse<PaymentSettlementState>(row.State),
                row.ExternalReference,
                row.Version))
            .ToArray();
    }

    public async Task<IReadOnlyList<DiscrepancyCase>> ListAsync(
        DiscrepancyResolutionDisposition? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = database.ReconciliationDiscrepancies.AsNoTracking();
        if (status.HasValue)
        {
            var statusName = status.Value.ToString();
            query = query.Where(row => row.Status == statusName);
        }

        var rows = await query.OrderByDescending(row => row.OpenedAtUtc).ToListAsync(cancellationToken);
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
            .SingleAsync(item => item.ConflictKey == discrepancy.ConflictKey, cancellationToken);
        row.Status = discrepancy.Status.ToString();
        row.AssigneeActorId = discrepancy.AssigneeActorId;
        row.ResolutionReason = discrepancy.ResolutionReason;
        row.ResolvedAtUtc = discrepancy.ResolvedAtUtc;

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = Guid.TryParse(discrepancy.AssigneeActorId, out var uid) ? uid : null,
            ActorJob = uid == Guid.Empty ? discrepancy.AssigneeActorId : null,
            EntityType = "Discrepancy",
            EntityRef = discrepancy.ConflictKey,
            CorrelationId = discrepancy.PaymentReference,
            AtUtc = clock.GetUtcNow(),
            Action = "discrepancy_resolved",
            Reason = discrepancy.ResolutionReason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { status = row.Status })
        });

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> TryBeginEventAsync(string consumerName, string eventId, CancellationToken cancellationToken = default)
    {
        if (await database.ReconciliationConsumerInbox.AsNoTracking()
            .AnyAsync(row => row.ConsumerName == consumerName && row.EventId == eventId, cancellationToken))
        {
            return false;
        }

        database.ReconciliationConsumerInbox.Add(new ReconciliationConsumerInboxRow
        {
            ConsumerName = consumerName,
            EventId = eventId
        });
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task MarkCompletedAsync(string consumerName, string eventId, CancellationToken cancellationToken = default)
    {
        await database.ReconciliationConsumerInbox
            .Where(row => row.ConsumerName == consumerName && row.EventId == eventId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CompletedAt, clock.GetUtcNow()), cancellationToken);
    }

    public async Task<PaymentTimelineView?> GetTimelineAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var payment = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);
        if (payment is null)
        {
            return null;
        }

        var transitions = await database.PaymentStateTransitions.AsNoTracking()
            .Where(item => item.PaymentId == payment.Id)
            .OrderBy(item => item.Sequence)
            .Select(item => new PaymentTransition(
                Enum.Parse<PaymentStateKind>(item.FromState),
                Enum.Parse<PaymentStateKind>(item.ToState),
                item.EvidenceRef ?? string.Empty,
                item.Reason,
                item.AtUtc))
            .ToListAsync(cancellationToken);

        var postings = await (
            from journal in database.Journals.AsNoTracking()
            join entry in database.LedgerEntries.AsNoTracking() on journal.Id equals entry.JournalId
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where journal.PaymentId == payment.Id
            orderby journal.PostedAt, entry.LineNo
            select new LinkedPostingSummary(journal.EventReference, account.Code, entry.SignedAmount, journal.PostedAt))
            .ToListAsync(cancellationToken);

        var receipts = await database.NotificationDeliveries.AsNoTracking()
            .Where(item => item.PaymentId == payment.Id)
            .OrderBy(item => item.CreatedAt)
            .Select(item => new ReceiptDeliverySummary(item.Channel, item.DestinationKey, item.Status, item.AttemptCount))
            .ToListAsync(cancellationToken);

        var discrepancies = await database.ReconciliationDiscrepancies.AsNoTracking()
            .Where(item => item.PaymentReference == payment.Reference)
            .OrderBy(item => item.OpenedAtUtc)
            .Select(item => new OpenDiscrepancySummary(
                item.ConflictKey, item.ConflictType, item.EvidenceSourcesJson, item.Reason, item.Status))
            .ToListAsync(cancellationToken);

        return new PaymentTimelineView(
            payment.Reference,
            Enum.Parse<PaymentStateKind>(payment.State),
            Enum.Parse<PaymentChannel>(payment.Channel),
            payment.RecipientPhone is { Length: > 0 } phone ? EgyptianPhoneNormalizer.Mask(phone) : null,
            payment.Principal,
            payment.Fee,
            payment.Total,
            payment.Commission,
            CurrencyCodes.Egp,
            payment.BillerCode,
            payment.ServiceCode,
            payment.ExternalReference,
            payment.BusinessDate,
            payment.CreatedAt,
            transitions,
            postings,
            receipts,
            discrepancies);
    }

    public async Task<IReadOnlyList<Payment>> GetPayerHistoryAsync(
        string payerId,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(payerId, out var uid))
        {
            return [];
        }

        var rows = await database.Payments.AsNoTracking()
            .Where(item => item.PayerId == uid)
            .OrderByDescending(item => item.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return rows.Select(row => Payment.Rehydrate(
            row.Reference,
            row.Version,
            row.BusinessDate,
            Enum.Parse<PaymentChannel>(row.Channel),
            row.PayerId.ToString("D"),
            row.FundingWalletId.ToString("D"),
            row.BillerCode,
            row.ServiceCode,
            row.AccountReference,
            row.InvoiceId,
            row.BillingPeriod,
            row.QuoteId,
            row.RecipientPhone,
            row.Principal,
            row.Fee,
            row.Total,
            row.Commission,
            CurrencyCodes.Egp,
            row.PricingVersion,
            row.RuleVersion,
            row.ExternalReference,
            row.FailureReason,
            row.CreatedAt,
            row.FirstUncertainAtUtc,
            Enum.Parse<PaymentStateKind>(row.State),
            [])).ToArray();
    }

    async Task<Payment?> IDisputeCaseStore.FindPaymentAsync(string paymentReference, CancellationToken cancellationToken)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);
        if (row is null)
        {
            return null;
        }

        return Payment.Rehydrate(
            row.Reference, row.Version, row.BusinessDate, Enum.Parse<PaymentChannel>(row.Channel),
            row.PayerId.ToString("D"), row.FundingWalletId.ToString("D"), row.BillerCode, row.ServiceCode,
            row.AccountReference, row.InvoiceId, row.BillingPeriod, row.QuoteId, row.RecipientPhone,
            row.Principal, row.Fee, row.Total, row.Commission, CurrencyCodes.Egp, row.PricingVersion,
            row.RuleVersion, row.ExternalReference, row.FailureReason, row.CreatedAt, row.FirstUncertainAtUtc,
            Enum.Parse<PaymentStateKind>(row.State), []);
    }

    public async Task<CompletedDisputeCase?> FindByIdAsync(string disputeId, CancellationToken cancellationToken = default)
    {
        var row = await database.RefundRequests.AsNoTracking()
            .SingleOrDefaultAsync(item => item.DisputeId == disputeId, cancellationToken);
        return row is null ? null : MapDispute(row);
    }

    public async Task<CompletedDisputeCase?> FindActiveOrApprovedForPaymentAsync(
        string paymentReference,
        CancellationToken cancellationToken = default)
    {
        var row = await database.RefundRequests.AsNoTracking()
            .Where(item => item.PaymentReference == paymentReference &&
                           (item.Status == nameof(DisputeStatus.Pending) || item.Status == nameof(DisputeStatus.Approved)))
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : MapDispute(row);
    }

    public async Task SaveAsync(CompletedDisputeCase dispute, CancellationToken cancellationToken = default)
    {
        var row = await database.RefundRequests
            .SingleOrDefaultAsync(item => item.DisputeId == dispute.DisputeId, cancellationToken);

        if (row is null)
        {
            database.RefundRequests.Add(new RefundRequestRow
            {
                DisputeId = dispute.DisputeId,
                PaymentReference = dispute.PaymentReference,
                RequestedByActorId = dispute.RequestedByActorId,
                Channel = dispute.Channel.ToString(),
                RefundAmount = dispute.RefundAmount,
                Reason = dispute.Reason,
                Status = dispute.Status.ToString(),
                CashReturnStatus = dispute.CashReturnStatus.ToString(),
                RefundReference = dispute.RefundReference,
                DecidedByActorId = dispute.DecidedByActorId,
                DecisionReason = dispute.DecisionReason,
                CreatedAt = dispute.CreatedAtUtc,
                DecidedAt = dispute.DecidedAtUtc
            });
        }
        else
        {
            row.Status = dispute.Status.ToString();
            row.CashReturnStatus = dispute.CashReturnStatus.ToString();
            row.RefundReference = dispute.RefundReference;
            row.DecidedByActorId = dispute.DecidedByActorId;
            row.DecisionReason = dispute.DecisionReason;
            row.DecidedAt = dispute.DecidedAtUtc;
        }

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<string> PostCompletedRefundAsync(
        string disputeId,
        string paymentReference,
        string fundingWalletId,
        decimal principal,
        decimal fee,
        decimal commission,
        string approvedByActorId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var refundRef = $"REF-{disputeId}";
        var walletId = Guid.Parse(fundingWalletId);

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await PostgresPaymentLedgerHelpers.LockWalletAsync(database, walletId, cancellationToken);

        var payment = await database.Payments.AsNoTracking()
            .SingleAsync(item => item.Reference == paymentReference, cancellationToken);

        var total = principal + fee;
        var preRefundAvailable = await PostgresPaymentLedgerHelpers.ComputeBucketBalanceAsync(
            database, walletId, WalletTopUpPolicy.AvailableKind, cancellationToken);

        var lines = new List<(Guid?, string, string, decimal)>
        {
            (walletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(walletId), total),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.RedressExpenseCode, -principal),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.FeeIncomeCode, -fee)
        };

        if (commission > 0m)
        {
            var recoverable = Math.Min(commission, Math.Max(0m, preRefundAvailable));
            var shortfall = commission - recoverable;

            lines.Add((null, "SystemAccount", PostgresPaymentLedgerHelpers.CommissionExpenseCode, commission));
            if (recoverable > 0m)
            {
                lines.Add((walletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(walletId), -recoverable));
            }

            if (shortfall > 0m)
            {
                lines.Add((null, "SystemAccount", $"SYSTEM:AGENT_RECEIVABLE:{walletId:N}", -shortfall));
            }
        }

        await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
            database,
            refundRef,
            "CompletedPaymentCompensation",
            payment.Id,
            reversesId: null,
            now,
            lines,
            cancellationToken);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = Guid.TryParse(approvedByActorId, out var uid) ? uid : null,
            ActorJob = uid == Guid.Empty ? approvedByActorId : null,
            EntityType = "RefundRequest",
            EntityRef = disputeId,
            CorrelationId = paymentReference,
            AtUtc = now,
            Action = "completed_payment_refund_approved",
            Reason = reason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { refundRef, paymentReference, total })
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return refundRef;
    }

    private void AddEvidenceRow(SettlementEvidence evidence, DateTimeOffset recordedAt)
    {
        database.SettlementEvidence.Add(new SettlementEvidenceRow
        {
            EvidenceKey = BuildEvidenceKey(evidence),
            BillerCode = evidence.BillerCode,
            FileId = evidence.FileId,
            RowNumber = evidence.RowNumber,
            PaymentReference = evidence.PaymentReference,
            Outcome = evidence.Outcome.ToString(),
            RecordedAt = recordedAt
        });
    }

    private static string BuildEvidenceKey(SettlementEvidence evidence) =>
        $"{evidence.BillerCode}:{evidence.FileId}:{evidence.RowNumber}:{evidence.PaymentReference}:{evidence.Outcome}";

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

    private static CompletedDisputeCase MapDispute(RefundRequestRow row) =>
        new(
            row.DisputeId,
            row.PaymentReference,
            row.RequestedByActorId,
            Enum.Parse<PaymentChannel>(row.Channel),
            row.RefundAmount,
            row.Reason,
            Enum.Parse<DisputeStatus>(row.Status),
            Enum.Parse<CashReturnStatus>(row.CashReturnStatus),
            row.RefundReference,
            row.DecidedByActorId,
            row.DecisionReason,
            row.CreatedAt,
            row.DecidedAt);
}
