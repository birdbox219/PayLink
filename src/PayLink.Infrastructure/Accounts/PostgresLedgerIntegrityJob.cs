using Microsoft.EntityFrameworkCore;
using PayLink.Application.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresLedgerIntegrityJob(PayLinkDbContext db) : ILedgerIntegrityJob
{
    public async Task<LedgerIntegrityReport> RunAsync(DateOnly businessDate, CancellationToken cancellationToken)
    {
        // One statement gives all checks one committed snapshot. Carry opening balances
        // forward and reconstruct outstanding obligations before any later settlement.
        var findings = await db.Database.SqlQuery<LedgerFinding>($"""
            WITH bounds AS (
                SELECT {businessDate}::timestamp AT TIME ZONE 'Africa/Cairo' AS start_at,
                       {businessDate.AddDays(1)}::timestamp AT TIME ZONE 'Africa/Cairo' AS end_at
            ), daily AS (
                SELECT j.* FROM journals j, bounds b
                WHERE j."PostedAt" >= b.start_at AND j."PostedAt" < b.end_at
            ), balances AS (
                SELECT a."WalletId" AS wallet, a."Kind" AS bucket, sum(e."SignedAmount") AS amount
                FROM ledger_entries e JOIN posting_accounts a ON a."Id" = e."PostingAccountId"
                JOIN journals j ON j."Id" = e."JournalId" CROSS JOIN bounds b
                WHERE j."PostedAt" < b.end_at AND a."WalletId" IS NOT NULL AND a."Kind" IN ('Available','Held')
                GROUP BY a."WalletId", a."Kind"
            ), obligations AS (
                SELECT p."FundingWalletId" AS wallet, sum(p."Total") AS due
                FROM payments p CROSS JOIN bounds b
                WHERE p."CreatedAt" < b.end_at AND coalesce((
                    SELECT t."FromState" FROM payment_state_transitions t
                    WHERE t."PaymentReference" = p."Reference" AND t."OccurredAtUtc" >= b.end_at
                    ORDER BY t."SequenceNo" LIMIT 1
                ), p."State") IN ('FundsHeld','SentToBiller','Unknown')
                GROUP BY p."FundingWalletId"
            )
            SELECT 'JournalImbalance' AS "Issue", j."EventReference" AS "Reference", NULL::text AS "Bucket",
                   sum(e."SignedAmount") AS "Actual", 0::numeric AS "Expected"
            FROM daily j JOIN ledger_entries e ON j."Id" = e."JournalId"
            GROUP BY j."EventReference" HAVING sum(e."SignedAmount") <> 0
            UNION ALL
            SELECT 'NegativeBucket', wallet::text, bucket, amount, 0 FROM balances WHERE amount < 0
            UNION ALL
            SELECT 'HoldMismatch', wallet::text, 'Held', coalesce(amount,0), coalesce(due,0)
            FROM (SELECT * FROM balances WHERE bucket = 'Held') held FULL JOIN obligations USING (wallet)
            WHERE coalesce(amount,0) <> coalesce(due,0)
            UNION ALL
            SELECT 'MissingAudit', j."EventReference", NULL, 0, 0 FROM daily j
            LEFT JOIN payments p ON p."Id" = j."PaymentId"
            WHERE NOT EXISTS (
                SELECT 1 FROM audit_logs a WHERE a."EntityRef" = j."EventReference"
            )
            AND NOT EXISTS (
                SELECT 1 FROM audit_logs a
                WHERE a."EntityType" = 'Payment' AND a."EntityRef" = p."Reference" AND (
                    (j."Kind" = 'Hold' AND a."Action" = 'payment_authorized') OR
                    (j."Kind" = 'Capture' AND a."Action" IN ('payment_completed','payment_settled_completed')) OR
                    (j."Kind" = 'Release' AND a."Action" IN ('payment_refunded','payment_settled_refunded')))
            )
            ORDER BY 1,2,3
            """).ToListAsync(cancellationToken);
        return new LedgerIntegrityReport(businessDate, findings);
    }
}
