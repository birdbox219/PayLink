using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AppendOnlyImmutableLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        GRANT SELECT, INSERT ON posting_accounts, journals, ledger_entries TO paylink_api;
                        GRANT SELECT, INSERT ON audit_logs TO paylink_api;
                        REVOKE UPDATE, DELETE, TRUNCATE ON posting_accounts, journals, ledger_entries, audit_logs FROM paylink_api;
                    END IF;
                END $$;
                """);

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION paylink_prevent_posted_mutation()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    RAISE EXCEPTION 'Table % is append-only; % on posted financial records is prohibited.', TG_TABLE_NAME, TG_OP
                        USING ERRCODE = 'restrict_violation';
                END;
                $$;

                CREATE TRIGGER trg_journals_append_only
                    BEFORE UPDATE OR DELETE ON journals
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_prevent_posted_mutation();

                CREATE TRIGGER trg_ledger_entries_append_only
                    BEFORE UPDATE OR DELETE ON ledger_entries
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_prevent_posted_mutation();

                CREATE TRIGGER trg_audit_logs_append_only
                    BEFORE UPDATE OR DELETE ON audit_logs
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_prevent_posted_mutation();
                """);

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION paylink_assert_journal_balanced()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    target_journal_id uuid;
                    line_count integer;
                    net_sum numeric(18,2);
                BEGIN
                    IF TG_TABLE_NAME = 'journals' THEN
                        target_journal_id := NEW."Id";
                    ELSE
                        target_journal_id := NEW."JournalId";
                    END IF;

                    SELECT count(*), COALESCE(sum("SignedAmount"), 0.00)
                    INTO line_count, net_sum
                    FROM ledger_entries
                    WHERE "JournalId" = target_journal_id;

                    IF line_count < 2 THEN
                        RAISE EXCEPTION 'Journal % must have at least two ledger entries (found %).', target_journal_id, line_count
                            USING ERRCODE = 'check_violation';
                    END IF;

                    IF net_sum <> 0.00 THEN
                        RAISE EXCEPTION 'Journal % must balance to 0.00 (sum is %).', target_journal_id, net_sum
                            USING ERRCODE = 'check_violation';
                    END IF;

                    RETURN NULL;
                END;
                $$;

                CREATE CONSTRAINT TRIGGER trg_journals_must_balance
                    AFTER INSERT ON journals
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_assert_journal_balanced();

                CREATE CONSTRAINT TRIGGER trg_ledger_entries_must_balance
                    AFTER INSERT ON ledger_entries
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_assert_journal_balanced();
                """);

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION paylink_assert_wallet_bucket_nonnegative()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    acct_wallet_id uuid;
                    acct_kind text;
                    bucket_sum numeric(18,2);
                BEGIN
                    SELECT "WalletId", "Kind"
                    INTO acct_wallet_id, acct_kind
                    FROM posting_accounts
                    WHERE "Id" = NEW."PostingAccountId";

                    IF acct_wallet_id IS NOT NULL AND acct_kind IN ('Available', 'Held') THEN
                        SELECT COALESCE(sum("SignedAmount"), 0.00)
                        INTO bucket_sum
                        FROM ledger_entries
                        WHERE "PostingAccountId" = NEW."PostingAccountId";

                        IF bucket_sum < 0.00 THEN
                            RAISE EXCEPTION 'Wallet % bucket % cannot be negative (sum is %).', acct_wallet_id, acct_kind, bucket_sum
                                USING ERRCODE = 'check_violation';
                        END IF;
                    END IF;

                    RETURN NULL;
                END;
                $$;

                CREATE CONSTRAINT TRIGGER trg_ledger_entries_wallet_nonnegative
                    AFTER INSERT ON ledger_entries
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW
                    EXECUTE FUNCTION paylink_assert_wallet_bucket_nonnegative();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_ledger_entries_wallet_nonnegative ON ledger_entries;
                DROP TRIGGER IF EXISTS trg_ledger_entries_must_balance ON ledger_entries;
                DROP TRIGGER IF EXISTS trg_journals_must_balance ON journals;
                DROP FUNCTION IF EXISTS paylink_assert_wallet_bucket_nonnegative();
                DROP FUNCTION IF EXISTS paylink_assert_journal_balanced();

                DROP TRIGGER IF EXISTS trg_audit_logs_append_only ON audit_logs;
                DROP TRIGGER IF EXISTS trg_ledger_entries_append_only ON ledger_entries;
                DROP TRIGGER IF EXISTS trg_journals_append_only ON journals;
                DROP FUNCTION IF EXISTS paylink_prevent_posted_mutation();

                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        REVOKE INSERT ON posting_accounts, journals, ledger_entries FROM paylink_api;
                    END IF;
                END $$;
                """);
        }
    }
}
