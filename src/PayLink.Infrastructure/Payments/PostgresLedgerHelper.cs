using Microsoft.EntityFrameworkCore;
using PayLink.Application.Events;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

internal static class PostgresLedgerHelper
{
    // All wallet posting paths hold the same row lock without granting the API write access to wallets.
    public static async Task LockWalletAsync(
        PayLinkDbContext database,
        Guid walletId,
        CancellationToken cancellationToken)
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Wallet locking requires a transaction.");
        }

        await database.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT public.paylink_lock_wallet({walletId})", cancellationToken);
    }

    internal sealed record JournalPostingLine(Guid PostingAccountId, decimal SignedAmount);

    public static async Task<(PostingAccountRow Available, PostingAccountRow Held)> EnsureWalletAccountsAsync(
        PayLinkDbContext database,
        Guid walletId,
        string currency,
        CancellationToken cancellationToken)
    {
        var available = await EnsureAccountAsync(
            database,
            walletId,
            kind: "Available",
            code: $"wallet:{walletId:D}:available",
            currency,
            cancellationToken);

        var held = await EnsureAccountAsync(
            database,
            walletId,
            kind: "Held",
            code: $"wallet:{walletId:D}:held",
            currency,
            cancellationToken);

        return (available, held);
    }

    public static Task<PostingAccountRow> EnsureSystemAccountAsync(
        PayLinkDbContext database,
        string kind,
        string code,
        string currency,
        CancellationToken cancellationToken) =>
        EnsureAccountAsync(database, walletId: null, kind, code, currency, cancellationToken);

    internal static async Task<PostingAccountRow> EnsureAccountAsync(
        PayLinkDbContext database,
        Guid? walletId,
        string kind,
        string code,
        string currency,
        CancellationToken cancellationToken)
    {
        var tracked = database.PostingAccounts.Local
            .SingleOrDefault(row => string.Equals(row.Code, code, StringComparison.Ordinal));
        if (tracked is not null)
        {
            return tracked;
        }

        var existing = await database.PostingAccounts
            .SingleOrDefaultAsync(row => row.Code == code, cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        // Do not call SaveChanges from inside a financial transaction. Besides flushing unrelated
        // tracked payment changes early, repeated flushes create provider savepoints between
        // account writes. The conflict-safe insert keeps concurrent account creation safe while
        // leaving the outer unit of work in charge of committing the financial changes once.
        var id = Guid.NewGuid();
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO posting_accounts ("Id", "WalletId", "Kind", "Code", "Currency")
            VALUES ({id}, {walletId}, {kind}, {code}, {currency})
            ON CONFLICT ("Code") DO NOTHING
            """, cancellationToken);

        return await database.PostingAccounts
            .SingleAsync(row => row.Code == code, cancellationToken);
    }

    public static async Task<(decimal Available, decimal Held)> ReadWalletBalancesAsync(
        PayLinkDbContext database,
        Guid walletId,
        CancellationToken cancellationToken)
    {
        var sums = await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where account.WalletId == walletId
            group entry.SignedAmount by account.Kind
            into bucket
            select new { Kind = bucket.Key, Total = bucket.Sum() })
            .ToListAsync(cancellationToken);

        var available = sums.SingleOrDefault(item => item.Kind == "Available")?.Total ?? 0.00m;
        var held = sums.SingleOrDefault(item => item.Kind == "Held")?.Total ?? 0.00m;
        return (available, held);
    }

    public static Guid StageBalancedJournal(
        PayLinkDbContext database,
        string eventReference,
        string kind,
        Guid? paymentId,
        Guid? reversesId,
        string currency,
        DateTimeOffset postedAtUtc,
        IReadOnlyList<JournalPostingLine> lines)
    {
        if (lines.Count < 2)
        {
            throw new InvalidOperationException("A balanced journal requires at least two posting lines.");
        }

        var sum = lines.Sum(line => line.SignedAmount);
        if (sum != 0.00m)
        {
            throw new InvalidOperationException($"Journal '{eventReference}' is unbalanced (sum={sum:F2}).");
        }

        var journalId = Guid.NewGuid();
        database.Journals.Add(new JournalRow
        {
            Id = journalId,
            EventReference = eventReference,
            Kind = kind,
            PaymentId = paymentId,
            ReversesId = reversesId,
            Currency = currency,
            PostedAt = postedAtUtc
        });

        for (var idx = 0; idx < lines.Count; idx++)
        {
            database.LedgerEntries.Add(new LedgerEntryRow
            {
                JournalId = journalId,
                LineNo = idx + 1,
                PostingAccountId = lines[idx].PostingAccountId,
                SignedAmount = lines[idx].SignedAmount
            });
        }

        return journalId;
    }

    public static void StageCompletedOutboxEvent(
        PayLinkDbContext database,
        IOutboxWriter outboxWriter,
        PaymentRow paymentRow,
        DateTimeOffset occurredAtUtc,
        string correlationId)
    {
        var payload = new PaymentCompletedEvent(
            PaymentId: paymentRow.Id,
            PaymentReference: paymentRow.Reference,
            BillerOrServiceName: $"{paymentRow.BillerCode}/{paymentRow.ServiceCode}",
            Principal: paymentRow.Principal,
            Fee: paymentRow.Fee,
            Total: paymentRow.Total,
            Currency: paymentRow.Currency.Trim(),
            PaymentStatus: nameof(PaymentStateKind.Completed),
            PaymentTimestampUtc: occurredAtUtc,
            PayerUserId: paymentRow.PayerId,
            AgentUserId: paymentRow.AgentId,
            SmsDestination: paymentRow.RecipientPhone);

        outboxWriter.Stage(OutboxEventFactory.CreateCompleted(Guid.NewGuid(), correlationId, payload, occurredAtUtc));
    }

    public static void StageFailedOutboxEvent(
        PayLinkDbContext database,
        IOutboxWriter outboxWriter,
        PaymentRow paymentRow,
        string refusalReason,
        DateTimeOffset occurredAtUtc,
        string correlationId)
    {
        var payload = new PaymentFailedEvent(
            PaymentId: paymentRow.Id,
            PaymentReference: paymentRow.Reference,
            BillerOrServiceName: $"{paymentRow.BillerCode}/{paymentRow.ServiceCode}",
            Principal: paymentRow.Principal,
            Fee: paymentRow.Fee,
            Total: paymentRow.Total,
            Currency: paymentRow.Currency.Trim(),
            PaymentStatus: nameof(PaymentStateKind.Refunded),
            PaymentTimestampUtc: occurredAtUtc,
            PayerUserId: paymentRow.PayerId,
            AgentUserId: paymentRow.AgentId,
            SmsDestination: paymentRow.RecipientPhone,
            RefusalReason: refusalReason);

        outboxWriter.Stage(OutboxEventFactory.CreateFailed(Guid.NewGuid(), correlationId, payload, occurredAtUtc));
    }

    public static async Task AppendTransitionsAsync(
        PayLinkDbContext database,
        string paymentReference,
        IReadOnlyList<PaymentTransition> transitions,
        CancellationToken cancellationToken)
    {
        var existingCount = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(row => row.PaymentReference == paymentReference, cancellationToken);

        for (var i = existingCount; i < transitions.Count; i++)
        {
            var transition = transitions[i];
            database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
            {
                Id = Guid.NewGuid(),
                PaymentReference = paymentReference,
                SequenceNo = i + 1,
                FromState = transition.From.ToString(),
                ToState = transition.To.ToString(),
                EvidenceReference = transition.EvidenceReference,
                Reason = transition.Reason,
                OccurredAtUtc = transition.OccurredAtUtc
            });
        }
    }

    public static async Task<Payment> RehydratePaymentAsync(
        PayLinkDbContext database,
        PaymentRow row,
        CancellationToken cancellationToken)
    {
        var transitionRows = await database.PaymentStateTransitions.AsNoTracking()
            .Where(item => item.PaymentReference == row.Reference)
            .OrderBy(item => item.SequenceNo)
            .ToListAsync(cancellationToken);

        var transitions = transitionRows
            .Select(item => new PaymentTransition(
                Enum.Parse<PaymentStateKind>(item.FromState),
                Enum.Parse<PaymentStateKind>(item.ToState),
                item.EvidenceReference,
                item.Reason,
                item.OccurredAtUtc))
            .ToArray();

        return Payment.Rehydrate(
            reference: row.Reference,
            version: row.Version,
            businessDate: row.BusinessDate,
            channel: Enum.Parse<PaymentChannel>(row.Channel),
            payerId: row.PayerId.ToString("D"),
            fundingWalletId: row.FundingWalletId.ToString("D"),
            billerCode: row.BillerCode ?? string.Empty,
            serviceCode: row.ServiceCode ?? string.Empty,
            accountReference: row.AccountReference ?? string.Empty,
            invoiceId: row.InvoiceId,
            billingPeriod: row.BillingPeriod,
            quoteId: row.QuoteId ?? string.Empty,
            recipientPhone: row.RecipientPhone,
            principal: row.Principal,
            fee: row.Fee,
            total: row.Total,
            commission: row.Commission,
            currency: row.Currency.Trim(),
            pricingVersion: row.PricingVersion ?? "srs-v1",
            ruleVersion: row.RuleVersion ?? "2026-11",
            externalReference: row.ExternalReference,
            failureReason: row.FailureReason,
            createdAtUtc: row.CreatedAt,
            firstUncertainAtUtc: row.FirstUncertainAtUtc,
            state: Enum.Parse<PaymentStateKind>(row.State),
            transitions: transitions);
    }
}
