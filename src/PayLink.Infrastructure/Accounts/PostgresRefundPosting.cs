using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Persistence;
using static PayLink.Infrastructure.Payments.PostgresLedgerHelper;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresRefundPosting(PayLinkDbContext db, TimeProvider clock) : IPaymentCompensationPort
{
    public async Task<string> PostCompletedRefundAsync(
        string disputeId, string paymentReference, string fundingWalletId,
        decimal principal, decimal fee, decimal commission, string approvedByActorId,
        string reason, RefundFunding funding, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var wallet = Guid.Parse(fundingWalletId);
        var sale = await db.Payments.AsNoTracking().SingleAsync(x => x.Reference == paymentReference, ct);
        if (sale.State != "Completed" || sale.FundingWalletId != wallet || sale.Total != principal + fee ||
            sale.Principal != principal || sale.Fee != fee || sale.Commission != commission ||
            (commission > 0 && sale.AgentId != sale.PayerId) ||
            !await db.Wallets.AnyAsync(w => w.Id == wallet && w.OwnerId == sale.PayerId, ct))
            throw new DisputeWorkflowException("Funding wallet or completed sale does not match.");

        await LockWalletAsync(db, wallet, ct);
        var capture = await db.Journals.AsNoTracking()
            .SingleOrDefaultAsync(j => j.PaymentId == sale.Id && j.Kind == "Capture", ct);
        if (capture is null || await db.Journals.AnyAsync(j => j.ReversesId == capture.Id, ct))
            throw new DisputeWorkflowException("A unique unreversed capture is required.");

        var currency = sale.Currency.Trim();
        var (available, _) = await EnsureWalletAccountsAsync(db, wallet, currency, ct);
        var lines = new List<JournalPostingLine> { new(available.Id, sale.Total) };

        async Task PostAsync(string kind, string code, decimal amount)
        {
            if (amount == 0) return;
            var account = await EnsureSystemAccountAsync(db, kind, code, currency, ct);
            lines.Add(new(account.Id, amount));
        }

        await PostAsync("FeeIncome", "system:fee-income", -fee);
        if (funding == RefundFunding.BillerReversal)
            await PostAsync("BillerPayable", $"system:biller-payable:{sale.BillerCode}", -principal);
        else if (funding == RefundFunding.PayLinkRedress)
            await PostAsync("PayLinkRedress", "system:paylink-redress", -principal);
        else
            throw new DisputeWorkflowException("Invalid funding basis.");

        if (commission > 0)
        {
            // Only the pre-refund float is eligible. Never consume the buyer's cash return.
            var balance = await ReadWalletBalancesAsync(db, wallet, ct);
            var recovered = Math.Min(commission, Math.Max(0, balance.Available));
            await PostAsync("CommissionExpense", "system:commission-expense", commission);
            if (recovered > 0) lines.Add(new(available.Id, -recovered));
            await PostAsync("AgentReceivable", ReceivableCode(wallet), recovered - commission);
        }

        var reference = $"RFD-{disputeId}";
        StageBalancedJournal(db, reference, "Refund", sale.Id, capture.Id, currency, clock.GetUtcNow(), lines);
        return reference;
    }

    private static string ReceivableCode(Guid wallet) => $"system:agent-receivable:{wallet:D}";

    // Caller holds the funding wallet lock and stages the incoming credit in the same transaction.
    internal static async Task<decimal> RecoverAsync(PayLinkDbContext database, Guid wallet, decimal credit,
        string sourceRef, DateTimeOffset at, CancellationToken ct)
    {
        var code = ReceivableCode(wallet);
        var account = await database.PostingAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Code == code, ct);
        if (account is null) return 0;
        var balance = await database.LedgerEntries.Where(e => e.PostingAccountId == account.Id)
            .SumAsync(e => e.SignedAmount, ct);
        var amount = Math.Min(-balance, credit);
        if (amount <= 0) return 0;

        var (available, _) = await EnsureWalletAccountsAsync(database, wallet, "EGP", ct);
        var reference = $"REC-{sourceRef}";
        StageBalancedJournal(database, reference, "AgentRecovery", null, null, "EGP", at,
            [new(available.Id, -amount), new(account.Id, amount)]);
        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorJob = "agent-recovery",
            AtUtc = at,
            EntityType = "Journal",
            EntityRef = reference,
            CorrelationId = sourceRef,
            Action = "agent_receivable_recovered",
            Reason = "Recover reversed commission from incoming float."
        });
        return amount;
    }
}
