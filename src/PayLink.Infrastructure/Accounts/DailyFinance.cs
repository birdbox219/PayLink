using Microsoft.EntityFrameworkCore;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed record BillerDay(string BillerCode, int CompletedCount, decimal CompletedPrincipal, decimal GrossFees,
    decimal Commissions, int RefundCount, decimal Refunds, decimal ReversedFees, decimal ReversedCommissions,
    int FailedCount, int RejectedCount, int PendingCount, decimal PendingTotal)
{
    public decimal NetFeeIncome => GrossFees - Commissions - ReversedFees + ReversedCommissions;
}

public sealed class DailyFinance(PayLinkDbContext db)
{
    public async Task<List<BillerDay>> ReadAsync(DateOnly date, CancellationToken ct)
    {
        var (start, end) = CairoBusinessDate.GetDayBoundsUtc(date);
        // Reduce to one record per payment before counting. A failed payment has
        // both Failed and Refunded transitions but exactly one release journal.
        return await db.Database.SqlQuery<BillerDay>($"""
            WITH posted AS (
              SELECT j."PaymentId" id,
                bool_or(j."Kind"='Hold') held,
                bool_or(j."Kind" IN ('Capture','Release')) settled,
                bool_or(j."Kind"='Capture' AND j."PostedAt">={start}) captured,
                bool_or(j."Kind"='Release' AND j."PostedAt">={start}) released,
                bool_or(j."Kind"='Refund' AND j."PostedAt">={start}) refunded,
                sum(CASE WHEN j."Kind"='Capture' AND j."PostedAt">={start} AND a."Kind"='BillerPayable' THEN e."SignedAmount" ELSE 0 END) principal,
                sum(CASE WHEN j."Kind"='Capture' AND j."PostedAt">={start} AND a."Kind"='FeeIncome' THEN e."SignedAmount" ELSE 0 END) fee,
                sum(CASE WHEN j."Kind"='Capture' AND j."PostedAt">={start} AND a."Kind"='CommissionExpense' THEN -e."SignedAmount" ELSE 0 END) commission,
                sum(CASE WHEN j."Kind"='Refund' AND j."PostedAt">={start} AND a."Kind" IN ('BillerPayable','PayLinkRedress','FeeIncome') THEN -e."SignedAmount" ELSE 0 END) refund,
                sum(CASE WHEN j."Kind"='Refund' AND j."PostedAt">={start} AND a."Kind"='FeeIncome' THEN -e."SignedAmount" ELSE 0 END) reversed_fee,
                sum(CASE WHEN j."Kind"='Refund' AND j."PostedAt">={start} AND a."Kind"='CommissionExpense' THEN e."SignedAmount" ELSE 0 END) reversed_commission
              FROM journals j JOIN ledger_entries e ON e."JournalId"=j."Id"
              JOIN posting_accounts a ON a."Id"=e."PostingAccountId"
              WHERE j."PostedAt"<{end} AND j."PaymentId" IS NOT NULL
              GROUP BY j."PaymentId"
            )
            SELECT p."BillerCode" AS "BillerCode",
              (count(*) FILTER (WHERE captured))::int AS "CompletedCount", coalesce(sum(principal),0) AS "CompletedPrincipal",
              coalesce(sum(fee),0) AS "GrossFees", coalesce(sum(commission),0) AS "Commissions",
              (count(*) FILTER (WHERE refunded))::int AS "RefundCount", coalesce(sum(refund),0) AS "Refunds",
              coalesce(sum(reversed_fee),0) AS "ReversedFees", coalesce(sum(reversed_commission),0) AS "ReversedCommissions",
              (count(*) FILTER (WHERE released))::int AS "FailedCount",
              (count(*) FILTER (WHERE p."State"='Rejected'))::int AS "RejectedCount",
              (count(*) FILTER (WHERE held AND NOT settled))::int AS "PendingCount",
              coalesce(sum(p."Total") FILTER (WHERE held AND NOT settled),0) AS "PendingTotal"
            FROM payments p LEFT JOIN posted ON posted.id=p."Id"
            WHERE p."BillerCode" IS NOT NULL AND (captured OR released OR refunded OR (held AND NOT settled)
              OR (p."State"='Rejected' AND p."CreatedAt">={start} AND p."CreatedAt"<{end}))
            GROUP BY p."BillerCode" ORDER BY p."BillerCode"
            """).ToListAsync(ct);
    }
}
