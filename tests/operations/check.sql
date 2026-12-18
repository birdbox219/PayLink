\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT count(*) payments, count(distinct "Reference") distinct_refs,
       count(*) FILTER (WHERE "State"='Completed') completed,
       count(*) FILTER (WHERE "State" IN ('FundsHeld','SentToBiller','Unknown')) pending
FROM payments;
SELECT "Kind", count(*) FROM journals GROUP BY 1 ORDER BY 1;
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM journals j LEFT JOIN ledger_entries e ON j."Id"=e."JournalId"
             GROUP BY j."Id" HAVING count(e."JournalId")<2 OR sum(e."SignedAmount")<>0)
    THEN RAISE EXCEPTION 'Unbalanced or empty journal'; END IF;
  IF EXISTS (SELECT 1 FROM journals WHERE "Kind"='Capture' GROUP BY "PaymentId" HAVING count(*)>1)
    THEN RAISE EXCEPTION 'Duplicate capture'; END IF;
  IF EXISTS (SELECT 1 FROM payments p LEFT JOIN journals j ON j."PaymentId"=p."Id" AND j."Kind"='Capture'
             WHERE p."State"='Completed' AND j."Id" IS NULL)
    THEN RAISE EXCEPTION 'Missing capture'; END IF;
  IF EXISTS (
    WITH balances AS (
      SELECT a."WalletId" wallet, a."Kind" bucket, sum(e."SignedAmount") amount
      FROM posting_accounts a JOIN ledger_entries e ON e."PostingAccountId"=a."Id"
      WHERE a."WalletId" IS NOT NULL AND a."Kind" IN ('Available','Held') GROUP BY 1,2
    ), obligations AS (
      SELECT "FundingWalletId" wallet, sum("Total") due FROM payments
      WHERE "State" IN ('FundsHeld','SentToBiller','Unknown') GROUP BY 1
    )
    SELECT 1 FROM balances WHERE amount<0
    UNION ALL
    SELECT 1 FROM (SELECT * FROM balances WHERE bucket='Held') held FULL JOIN obligations USING(wallet)
    WHERE coalesce(amount,0)<>coalesce(due,0)
  ) THEN RAISE EXCEPTION 'Negative balance or mismatched hold'; END IF;
END $$;
COMMIT;
