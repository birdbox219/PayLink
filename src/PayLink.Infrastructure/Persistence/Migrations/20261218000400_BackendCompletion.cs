using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace PayLink.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PayLinkDbContext))]
[Migration("20261218000400_BackendCompletion")]
public sealed class BackendCompletion : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE users ADD COLUMN email_opt_in boolean NOT NULL DEFAULT false;
        CREATE INDEX ix_payment_history ON payments ("FundingWalletId", "CreatedAt", "Id");
        INSERT INTO billers ("Code","Active","Adapter","Name","Version")
            VALUES ('netco',true,'NetCo','NetCo',1);
        INSERT INTO biller_services ("BillerCode","Code","Active","InputFields","InquiryMode","Maximum","Minimum","Name","Version")
            VALUES ('netco','internet',true,'[{"Name":"account","Type":"text","Required":true}]','declared',10000,5,'Internet (unverified)',1);
        CREATE TABLE netco_batches (
            batch_id text PRIMARY KEY, cutoff timestamptz NOT NULL UNIQUE,
            due timestamptz NOT NULL CHECK (due > cutoff), csv bytea NOT NULL
        );
        CREATE TABLE netco_members (
            payment_id uuid PRIMARY KEY REFERENCES payments("Id"),
            batch_id text NOT NULL REFERENCES netco_batches(batch_id)
        );
        CREATE INDEX ix_netco_members ON netco_members(batch_id);
        CREATE TRIGGER sealed_netco BEFORE UPDATE OR DELETE OR TRUNCATE ON netco_batches
            FOR EACH STATEMENT EXECUTE FUNCTION paylink_prevent_posted_mutation();
        CREATE TRIGGER sealed_netco_members BEFORE UPDATE OR DELETE OR TRUNCATE ON netco_members
            FOR EACH STATEMENT EXECUTE FUNCTION paylink_prevent_posted_mutation();
        GRANT SELECT, INSERT ON netco_batches, netco_members TO paylink_api;
        GRANT UPDATE(email_opt_in) ON users TO paylink_api;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE netco_members, netco_batches;
        DELETE FROM biller_services WHERE "BillerCode"='netco' AND "Code"='internet';
        DELETE FROM billers WHERE "Code"='netco';
        DROP INDEX ix_payment_history;
        ALTER TABLE users DROP COLUMN email_opt_in;
        """);
}
