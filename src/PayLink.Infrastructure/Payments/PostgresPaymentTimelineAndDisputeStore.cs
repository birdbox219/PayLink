using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresPaymentTimelineAndDisputeStore(PayLinkDbContext database, TimeProvider clock)
    : IPaymentTimelineReader, IDisputeCaseStore, IRefundQueries
{
    public async Task<CompletedDisputeCase> ExecuteExclusiveAsync(
        RefundCommand command, Func<Task<CompletedDisputeCase>> operation, CancellationToken ct)
    {
        await using var tx = await database.Database.BeginTransactionAsync(ct);
        async Task LockAsync(string key) => await database.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 24))", ct);

        // First serialize retries, then all competing decisions even across different actors/keys.
        await LockAsync($"refund:{command.Actor}:{command.Operation}:{command.Key}");
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
        var previous = await database.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(
            r => r.ActorId == command.Actor && r.Operation == command.Operation && r.IdempotencyKey == command.Key, ct);
        if (previous is not null)
        {
            if (previous.IntentFingerprint != fingerprint)
                throw new DisputeWorkflowException("Idempotency key already used for a different request.");
            return JsonSerializer.Deserialize<CompletedDisputeCase>(previous.ResponseBody)!;
        }

        await LockAsync($"refund-resource:{command.Resource}");
        var result = await operation();
        database.IdempotencyRecords.Add(new IdempotencyRecordRow
        {
            ActorId = command.Actor,
            Operation = command.Operation,
            IdempotencyKey = command.Key,
            IntentFingerprint = fingerprint,
            StatusCode = 200,
            PaymentReference = result.PaymentReference,
            Location = $"/api/payments/{result.PaymentReference}/refund-requests",
            ResponseBody = JsonSerializer.Serialize(result),
            CreatedAtUtc = clock.GetUtcNow()
        });
        await database.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<IReadOnlyList<CompletedDisputeCase>> ListAsync(
        string? paymentReference, string? owner, int offset, CancellationToken ct)
    {
        var query = database.DisputeCases.AsNoTracking();
        if (owner is not null)
            query = query.Where(x => x.RequestedByActorId == owner && x.PaymentReference == paymentReference);
        else
            query = query.Where(x => x.Status == nameof(DisputeStatus.Pending));

        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.DisputeId)
            .Skip(offset).Take(50).ToListAsync(ct);
        return rows.Select(MapDispute).ToArray();
    }

    public async Task<PaymentTimelineView?> GetTimelineAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);

        if (row is null)
        {
            return null;
        }

        var transitions = await database.PaymentStateTransitions.AsNoTracking()
            .Where(item => item.PaymentReference == row.Reference)
            .OrderBy(item => item.SequenceNo)
            .Select(item => new PaymentTransition(
                Enum.Parse<PaymentStateKind>(item.FromState),
                Enum.Parse<PaymentStateKind>(item.ToState),
                item.EvidenceReference,
                item.Reason,
                item.OccurredAtUtc))
            .ToListAsync(cancellationToken);

        var linkedPostings = await (
            from journal in database.Journals.AsNoTracking()
            join entry in database.LedgerEntries.AsNoTracking() on journal.Id equals entry.JournalId
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where journal.PaymentId == row.Id
            orderby journal.PostedAt, entry.LineNo
            select new LinkedPostingSummary(
                journal.EventReference,
                account.Kind,
                entry.SignedAmount,
                journal.PostedAt))
            .ToListAsync(cancellationToken);

        var receipts = await database.NotificationDeliveries.AsNoTracking()
            .Where(item => item.PaymentId == row.Id)
            .OrderBy(item => item.CreatedAt)
            .Select(item => new ReceiptDeliverySummary(
                item.Channel,
                item.DestinationKey,
                item.Status,
                item.AttemptCount))
            .ToListAsync(cancellationToken);

        var discrepancies = await database.ReconciliationDiscrepancies.AsNoTracking()
            .Where(item => item.PaymentReference == row.Reference)
            .OrderBy(item => item.OpenedAtUtc)
            .ToListAsync(cancellationToken);

        var discrepancySummaries = discrepancies.Select(item =>
        {
            var sources = JsonSerializer.Deserialize<string[]>(item.EvidenceSourcesJson) ?? [];
            return new OpenDiscrepancySummary(
                item.ConflictKey,
                item.ConflictType,
                string.Join(", ", sources),
                item.Reason,
                item.Status);
        }).ToArray();

        return new PaymentTimelineView(
            Reference: row.Reference,
            State: Enum.Parse<PaymentStateKind>(row.State),
            Channel: Enum.Parse<PaymentChannel>(row.Channel),
            MaskedRecipientPhone: row.RecipientPhone,
            Principal: row.Principal,
            Fee: row.Fee,
            Total: row.Total,
            Commission: row.Commission,
            Currency: row.Currency.Trim(),
            BillerCode: row.BillerCode ?? string.Empty,
            ServiceCode: row.ServiceCode ?? string.Empty,
            ExternalReference: row.ExternalReference,
            BusinessDate: row.BusinessDate,
            CreatedAtUtc: row.CreatedAt,
            Transitions: transitions,
            LinkedPostings: linkedPostings,
            Receipts: receipts,
            OpenDiscrepancies: discrepancySummaries);
    }

    public async Task<IReadOnlyList<Payment>> GetPayerHistoryAsync(
        string payerId,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(payerId, out var payerGuid))
        {
            return [];
        }

        var rows = await database.Payments.AsNoTracking()
            .Where(item => item.PayerId == payerGuid)
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(cancellationToken);

        var result = new List<Payment>(rows.Count);
        foreach (var row in rows)
        {
            result.Add(await PostgresLedgerHelper.RehydratePaymentAsync(database, row, cancellationToken));
        }

        return result;
    }

    public async Task<Payment?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);

        return row is null
            ? null
            : await PostgresLedgerHelper.RehydratePaymentAsync(database, row, cancellationToken);
    }

    public async Task<CompletedDisputeCase?> FindByIdAsync(string disputeId, CancellationToken cancellationToken = default)
    {
        var row = await database.DisputeCases.AsNoTracking()
            .SingleOrDefaultAsync(item => item.DisputeId == disputeId, cancellationToken);

        return row is null ? null : MapDispute(row);
    }

    public async Task<CompletedDisputeCase?> FindActiveOrApprovedForPaymentAsync(
        string paymentReference,
        CancellationToken cancellationToken = default)
    {
        var row = await database.DisputeCases.AsNoTracking()
            .Where(item => item.PaymentReference == paymentReference
                && (item.Status == nameof(DisputeStatus.Pending) || item.Status == nameof(DisputeStatus.Approved)))
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : MapDispute(row);
    }

    public async Task SaveAsync(CompletedDisputeCase dispute, CancellationToken cancellationToken = default)
    {
        var existing = await database.DisputeCases
            .SingleOrDefaultAsync(item => item.DisputeId == dispute.DisputeId, cancellationToken);

        var before = new { status = existing?.Status, cashReturnStatus = existing?.CashReturnStatus };
        if (existing is null)
        {
            database.DisputeCases.Add(new DisputeCaseRow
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
                CreatedAtUtc = dispute.CreatedAtUtc,
                DecidedAtUtc = dispute.DecidedAtUtc
            });
        }
        else
        {
            existing.FundingBasis = dispute.FundingBasis;
            existing.CashReturnReference = dispute.CashReturnReference;
            existing.Status = dispute.Status.ToString();
            existing.CashReturnStatus = dispute.CashReturnStatus.ToString();
            existing.RefundReference = dispute.RefundReference;
            existing.DecidedByActorId = dispute.DecidedByActorId;
            existing.DecisionReason = dispute.DecisionReason;
            existing.DecidedAtUtc = dispute.DecidedAtUtc;
        }

        var returned = dispute.CashReturnStatus == CashReturnStatus.CashReturned;
        var actor = returned || existing is null ? dispute.RequestedByActorId : dispute.DecidedByActorId!;
        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = Guid.Parse(actor),
            AtUtc = clock.GetUtcNow(),
            EntityType = "Refund",
            EntityRef = returned ? dispute.DisputeId : dispute.RefundReference ?? dispute.DisputeId,
            CorrelationId = dispute.PaymentReference,
            Action = returned ? "refund_cash_returned" : $"refund_{dispute.Status.ToString().ToLowerInvariant()}",
            Reason = returned ? "Agent confirmed cash return" : dispute.DecisionReason ?? dispute.Reason,
            MaskedBefore = JsonSerializer.Serialize(before),
            MaskedAfter = JsonSerializer.Serialize(new
            {
                status = dispute.Status.ToString(),
                cashReturnStatus = dispute.CashReturnStatus.ToString(),
                fundingBasis = dispute.FundingBasis
            })
        });
    }

    private static CompletedDisputeCase MapDispute(DisputeCaseRow row) =>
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
            row.CreatedAtUtc,
            row.DecidedAtUtc,
            row.FundingBasis,
            row.CashReturnReference);
}
