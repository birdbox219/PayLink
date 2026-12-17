using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace PayLink.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PayLinkDbContext))]
[Migration("20261218000200_TransactionalAudit")]
public sealed class TransactionalAudit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Leave historical rows untouched. The server stamps new evidence, including
        -- inserts under savepoints, with the top-level PostgreSQL transaction ID.
        ALTER TABLE audit_logs ADD COLUMN "PostingTransaction" xid8;
        CREATE INDEX ix_audit_transaction ON audit_logs ("PostingTransaction");
        CREATE INDEX ix_audit_page ON audit_logs ("AtUtc", "Id");

        CREATE FUNCTION paylink_stamp_audit() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            NEW."PostingTransaction" := pg_current_xact_id();
            IF current_user = 'paylink_api' AND (
                num_nonnulls(NEW."ActorUserId", nullif(trim(NEW."ActorJob"), '')) <> 1 OR
                nullif(trim(NEW."Action"), '') IS NULL OR nullif(trim(NEW."EntityType"), '') IS NULL OR
                nullif(trim(NEW."EntityRef"), '') IS NULL OR nullif(trim(NEW."CorrelationId"), '') IS NULL OR
                nullif(trim(NEW."Reason"), '') IS NULL OR NEW."MaskedBefore" IS NULL OR NEW."MaskedAfter" IS NULL
            ) THEN
                RAISE EXCEPTION 'Incomplete audit evidence' USING ERRCODE = 'check_violation';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER trg_stamp_audit BEFORE INSERT ON audit_logs
            FOR EACH ROW EXECUTE FUNCTION paylink_stamp_audit();

        CREATE FUNCTION paylink_require_posting_audit() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
            journal_id uuid;
        BEGIN
            IF TG_TABLE_NAME = 'journals' THEN
                journal_id := NEW."Id";
            ELSE
                journal_id := NEW."JournalId";
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM public.audit_logs a JOIN public.journals j ON j."EventReference" = a."EntityRef"
                WHERE a."PostingTransaction" = pg_current_xact_id()
                  AND j."Id" = journal_id AND a."MaskedAfter"->>'journalId' = journal_id::text
            ) THEN
                RAISE EXCEPTION 'Missing same-transaction journal audit' USING ERRCODE = 'check_violation';
            END IF;
            RETURN NULL;
        END $$;
        CREATE CONSTRAINT TRIGGER trg_require_posting_audit AFTER INSERT ON journals
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (current_user = 'paylink_api')
            EXECUTE FUNCTION paylink_require_posting_audit();

        CREATE CONSTRAINT TRIGGER trg_require_entry_audit AFTER INSERT ON ledger_entries
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (current_user = 'paylink_api')
            EXECUTE FUNCTION paylink_require_posting_audit();

        CREATE TRIGGER trg_audit_no_truncate BEFORE TRUNCATE ON audit_logs
            FOR EACH STATEMENT EXECUTE FUNCTION paylink_prevent_posted_mutation();
        CREATE TRIGGER trg_catalog_audit_immutable BEFORE UPDATE OR DELETE OR TRUNCATE ON catalog_audit
            FOR EACH STATEMENT EXECUTE FUNCTION paylink_prevent_posted_mutation();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER trg_catalog_audit_immutable ON catalog_audit;
        DROP TRIGGER trg_audit_no_truncate ON audit_logs;
        DROP TRIGGER trg_require_entry_audit ON ledger_entries;
        DROP TRIGGER trg_require_posting_audit ON journals;
        DROP FUNCTION paylink_require_posting_audit();
        DROP TRIGGER trg_stamp_audit ON audit_logs;
        DROP FUNCTION paylink_stamp_audit();
        DROP INDEX ix_audit_page;
        ALTER TABLE audit_logs DROP COLUMN "PostingTransaction";
        """);
}
