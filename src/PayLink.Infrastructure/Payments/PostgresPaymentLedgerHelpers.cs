using Microsoft.EntityFrameworkCore;
using PayLink.Application.Events;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

internal static class PostgresPaymentLedgerHelpers
{
    public static Task LockWalletAsync(PayLinkDbContext database, Guid walletId, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM wallets WHERE "Id" = {walletId} FOR UPDATE""",
            cancellationToken);

    public static Task LockPaymentAsync(PayLinkDbContext database, string reference, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM payments WHERE "Reference" = {reference} FOR UPDATE""",
            cancellationToken);

    public static async Task<decimal> ComputeBucketBalanceAsync(
        PayLinkDbContext database,
        Guid walletId,
        string bucketKind,
        CancellationToken cancellationToken) =>
        await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where account.WalletId == walletId && account.Kind == bucketKind
            select (decimal?)entry.SignedAmount)
            .SumAsync(cancellationToken) ?? 0.00m;

    public static async Task<Guid> AppendBalancedJournalAsync(
        PayLinkDbContext database,
        string eventReference,
        string kind,
        Guid? paymentId,
        Guid? reversesId,
        DateTimeOffset postedAtUtc,
        IReadOnlyList<(Guid? WalletId, string AccountKind, string AccountCode, decimal SignedAmount)> lines,
        CancellationToken cancellationToken)
    {
        if (lines.Count < 2)
        {
            throw new InvalidOperationException("A posted journal requires at least two lines.");
        }

        if (lines.Sum(line => line.SignedAmount) != 0m)
        {
            throw new InvalidOperationException($"Journal '{eventReference}' does not balance to zero.");
        }

        var journalId = Guid.NewGuid();
        var accountIds = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            if (accountIds.ContainsKey(line.AccountCode))
            {
                continue;
            }

            var existing = await database.PostingAccounts.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Code == line.AccountCode, cancellationToken);
            if (existing is not null)
            {
                accountIds[line.AccountCode] = existing.Id;
                continue;
            }

            var createdId = Guid.NewGuid();
            database.PostingAccounts.Add(new PostingAccountRow
            {
                Id = createdId,
                WalletId = line.WalletId,
                Kind = line.AccountKind,
                Code = line.AccountCode,
                Currency = CurrencyCodes.Egp
            });
            accountIds[line.AccountCode] = createdId;
        }

        database.Journals.Add(new JournalRow
        {
            Id = journalId,
            EventReference = eventReference,
            Kind = kind,
            PaymentId = paymentId,
            ReversesId = reversesId,
            Currency = CurrencyCodes.Egp,
            PostedAt = postedAtUtc
        });

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            database.LedgerEntries.Add(new LedgerEntryRow
            {
                JournalId = journalId,
                LineNo = i + 1,
                PostingAccountId = accountIds[line.AccountCode],
                SignedAmount = line.SignedAmount
            });
        }

        return journalId;
    }

    public static async Task<string> ResolveBillerDisplayNameAsync(
        PayLinkDbContext database,
        string billerCode,
        string serviceCode,
        CancellationToken cancellationToken)
    {
        var names = await (
            from service in database.Services.AsNoTracking()
            join biller in database.Billers.AsNoTracking() on service.BillerCode equals biller.Code
            where service.BillerCode == billerCode && service.Code == serviceCode
            select new { BillerName = biller.Name, ServiceName = service.Name })
            .SingleOrDefaultAsync(cancellationToken);

        return names is null ? $"{billerCode} ({serviceCode})" : $"{names.BillerName} - {names.ServiceName}";
    }

    public static void StageCompletedOutbox(
        IOutboxWriter outbox,
        PaymentRow payment,
        string billerOrServiceName,
        DateTimeOffset occurredAtUtc)
    {
        var envelope = OutboxEventFactory.CreateCompleted(
            Guid.NewGuid(),
            payment.Reference,
            new PaymentCompletedEvent(
                payment.Id,
                payment.Reference,
                billerOrServiceName,
                payment.Principal,
                payment.Fee,
                payment.Total,
                CurrencyCodes.Egp,
                "Completed",
                occurredAtUtc,
                payment.PayerId,
                payment.AgentId,
                payment.RecipientPhone),
            occurredAtUtc);

        outbox.Stage(envelope);
    }

    public static void StageFailedOutbox(
        IOutboxWriter outbox,
        PaymentRow payment,
        string billerOrServiceName,
        string refusalReason,
        DateTimeOffset occurredAtUtc)
    {
        var envelope = OutboxEventFactory.CreateFailed(
            Guid.NewGuid(),
            payment.Reference,
            new PaymentFailedEvent(
                payment.Id,
                payment.Reference,
                billerOrServiceName,
                payment.Principal,
                payment.Fee,
                payment.Total,
                CurrencyCodes.Egp,
                "Refunded",
                occurredAtUtc,
                payment.PayerId,
                payment.AgentId,
                payment.RecipientPhone,
                refusalReason),
            occurredAtUtc);

        outbox.Stage(envelope);
    }

    public static string AvailableCode(Guid walletId) => WalletTopUpPolicy.AvailableAccountCode(walletId);
    public static string HeldCode(Guid walletId) => $"WALLET:{walletId:N}:HELD";
    public static string BillerPayableCode(string billerCode) => $"SYSTEM:BILLER_PAYABLE:{billerCode}";
    public const string FeeIncomeCode = "SYSTEM:FEE_INCOME:EGP";
    public const string CommissionExpenseCode = "SYSTEM:COMMISSION_EXPENSE:EGP";
    public const string RedressExpenseCode = "SYSTEM:REDRESS_EXPENSE:EGP";
}
