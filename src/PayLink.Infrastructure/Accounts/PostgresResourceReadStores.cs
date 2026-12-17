using Microsoft.EntityFrameworkCore;
using PayLink.Application.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresWalletReadStore(PayLinkDbContext database) : IWalletReadStore
{
    public async Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var wallet = await database.Wallets.AsNoTracking()
            .Where(row => row.OwnerId == ownerId)
            .OrderBy(row => row.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return wallet is null ? null : await BuildSummaryAsync(wallet, cancellationToken);
    }

    public async Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken)
    {
        var wallet = await database.Wallets.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == walletId, cancellationToken);

        return wallet is null ? null : await BuildSummaryAsync(wallet, cancellationToken);
    }

    public async Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(
        Guid walletId,
        CancellationToken cancellationToken)
    {
        return await BaseLedgerQuery(walletId)
            .OrderBy(item => item.PostedAt)
            .ThenBy(item => item.JournalId)
            .ThenBy(item => item.LineNo)
            .ToListAsync(cancellationToken);
    }

    public async Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
        Guid walletId,
        LedgerCursor? afterCursor,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await BuildLedgerPageQuery(walletId, afterCursor)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > limit;
        var items = hasMore ? rows.Take(limit).ToArray() : rows.ToArray();
        var nextCursor = hasMore
            ? new LedgerCursor(items[^1].PostedAt, items[^1].JournalId, items[^1].LineNo).Encode()
            : null;

        return new LedgerEntriesPage(items, nextCursor, hasMore);
    }

    internal IQueryable<LedgerEntryView> BuildLedgerPageQuery(Guid walletId, LedgerCursor? afterCursor)
    {
        var joined =
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            join journal in database.Journals.AsNoTracking() on entry.JournalId equals journal.Id
            where account.WalletId == walletId
            select new { entry, account, journal };

        if (afterCursor is not null)
        {
            var ts = afterCursor.TimestampUtc;
            var jid = afterCursor.JournalId;
            var jidText = jid.ToString("D");
            var lineNo = afterCursor.LineNo;

            joined = joined.Where(row =>
                row.journal.PostedAt > ts
                || (row.journal.PostedAt == ts
                    && (string.Compare(row.journal.Id.ToString(), jidText) > 0
                        || (row.journal.Id == jid && row.entry.LineNo > lineNo))));
        }

        return joined
            .OrderBy(row => row.journal.PostedAt)
            .ThenBy(row => row.journal.Id)
            .ThenBy(row => row.entry.LineNo)
            .Select(row => new LedgerEntryView(
                row.journal.Id,
                row.entry.LineNo,
                row.journal.EventReference,
                row.journal.Kind,
                row.account.Kind,
                row.entry.SignedAmount,
                row.journal.Currency,
                row.journal.PaymentId,
                row.journal.PostedAt));
    }

    private IQueryable<LedgerEntryView> BaseLedgerQuery(Guid walletId) =>
        BuildLedgerPageQuery(walletId, null);

    private async Task<WalletSummary> BuildSummaryAsync(WalletRow wallet, CancellationToken cancellationToken)
    {
        var sums = await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where account.WalletId == wallet.Id
            group entry.SignedAmount by account.Kind
            into bucket
            select new { Kind = bucket.Key, Total = bucket.Sum() })
            .ToListAsync(cancellationToken);

        var available = sums.SingleOrDefault(x => x.Kind == "Available")?.Total ?? 0.00m;
        var held = sums.SingleOrDefault(x => x.Kind == "Held")?.Total ?? 0.00m;

        return new WalletSummary(
            WalletId: wallet.Id,
            OwnerId: wallet.OwnerId,
            Currency: wallet.Currency,
            AvailableBalance: available,
            HeldBalance: held,
            CreatedAt: wallet.CreatedAt);
    }
}

public sealed class PostgresPaymentReadStore(PayLinkDbContext database) : IPaymentReadStore
{
    public async Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(
        Guid ownerId,
        CancellationToken cancellationToken, int limit, Guid? after)
    {
        var payments = database.Payments.AsNoTracking();
        if (after is Guid cursor)
        {
            var anchor = await (from payment in payments
                                join wallet in database.Wallets on payment.FundingWalletId equals wallet.Id
                                where payment.Id == cursor && wallet.OwnerId == ownerId
                                select new { payment.CreatedAt }).SingleOrDefaultAsync(cancellationToken);
            if (anchor is null) throw new ArgumentException("Invalid payment cursor.");
            payments = payments.Where(p => p.CreatedAt < anchor.CreatedAt ||
                (p.CreatedAt == anchor.CreatedAt && p.Id.CompareTo(cursor) < 0));
        }
        return await (
            from payment in payments
            join wallet in database.Wallets.AsNoTracking() on payment.FundingWalletId equals wallet.Id
            where wallet.OwnerId == ownerId
            orderby payment.CreatedAt descending, payment.Id descending
            select new PaymentSummaryView(
                payment.Id,
                payment.Reference,
                wallet.OwnerId,
                payment.PayerId,
                payment.AgentId,
                payment.FundingWalletId,
                payment.Channel,
                payment.State,
                payment.BusinessDate,
                payment.Principal,
                payment.Fee,
                payment.Total,
                payment.Commission,
                payment.CreatedAt, payment.ExternalReference))
            .Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<PaymentSummaryView?> GetPaymentByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        return await (
            from payment in database.Payments.AsNoTracking()
            join wallet in database.Wallets.AsNoTracking() on payment.FundingWalletId equals wallet.Id
            where payment.Reference == reference
            select new PaymentSummaryView(
                payment.Id,
                payment.Reference,
                wallet.OwnerId,
                payment.PayerId,
                payment.AgentId,
                payment.FundingWalletId,
                payment.Channel,
                payment.State,
                payment.BusinessDate,
                payment.Principal,
                payment.Fee,
                payment.Total,
                payment.Commission,
                payment.CreatedAt, payment.ExternalReference))
            .SingleOrDefaultAsync(cancellationToken);
    }
}

public sealed class PostgresAuditReadStore(PayLinkDbContext database) : IAuditReadStore
{
    public async Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(
        int limit,
        CancellationToken cancellationToken, AuditFilter? filter = null)
    {
        var rows = database.AuditLogs.AsNoTracking();
        if (filter?.FromUtc is { } start) rows = rows.Where(r => r.AtUtc >= start);
        if (filter?.ToUtc is { } end) rows = rows.Where(r => r.AtUtc < end);
        if (filter?.EntityType is { } type) rows = rows.Where(r => r.EntityType == type);
        if (filter?.EntityRef is { } subject) rows = rows.Where(r => r.EntityRef == subject);
        if (filter?.CorrelationId is { } correlation) rows = rows.Where(r => r.CorrelationId == correlation);
        if (filter?.BeforeUtc is { } at && filter.BeforeId is { } id)
            rows = rows.Where(r => r.AtUtc < at || (r.AtUtc == at && r.Id.CompareTo(id) < 0));

        var page = await rows.OrderByDescending(r => r.AtUtc).ThenByDescending(r => r.Id)
            .Take(limit).ToListAsync(cancellationToken);

        // Apply the same policy to historical records without modifying immutable evidence.
        return page.Select(r => new AuditEventView(r.Id, r.ActorUserId,
            r.ActorJob is null ? null : AuditMask.Reference(r.ActorJob), r.EntityType,
            AuditMask.Reference(r.EntityRef), r.Action, AuditMask.Reason(r.Action, r.Reason),
            r.CorrelationId is null ? null : AuditMask.Reference(r.CorrelationId),
            AuditMask.Changes(r.MaskedBefore), AuditMask.Changes(r.MaskedAfter), r.AtUtc)).ToArray();
    }
}
