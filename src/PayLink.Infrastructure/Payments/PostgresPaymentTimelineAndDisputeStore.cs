using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresPaymentTimelineAndDisputeStore(PayLinkDbContext database)
    : IPaymentTimelineReader, IDisputeCaseStore
{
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
            existing.Status = dispute.Status.ToString();
            existing.CashReturnStatus = dispute.CashReturnStatus.ToString();
            existing.RefundReference = dispute.RefundReference;
            existing.DecidedByActorId = dispute.DecidedByActorId;
            existing.DecisionReason = dispute.DecisionReason;
            existing.DecidedAtUtc = dispute.DecidedAtUtc;
        }

        await database.SaveChangesAsync(cancellationToken);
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
            row.DecidedAtUtc);
}

public sealed class UnsupportedPaymentCompensationPort : IPaymentCompensationPort
{
    public Task<string> PostCompletedRefundAsync(
        string disputeId,
        string paymentReference,
        string fundingWalletId,
        decimal principal,
        decimal fee,
        decimal commission,
        string approvedByActorId,
        string reason,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Post-completion dispute compensation requires Yehia's Accounts & Wallet compensation implementation.");
}
