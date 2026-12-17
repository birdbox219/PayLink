using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace PayLink.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PayLinkDbContext))]
[Migration("20261218000300_PricingRules")]
public sealed class PricingRules : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE pricing_rules (
            rule_key text NOT NULL,
            version integer NOT NULL CHECK (version > 0),
            settings jsonb NOT NULL CHECK (jsonb_typeof(settings) = 'object'),
            changed_at timestamptz NOT NULL DEFAULT now(),
            actor_id uuid,
            reason text NOT NULL CHECK (length(trim(reason)) BETWEEN 1 AND 500),
            PRIMARY KEY (rule_key, version)
        );
        INSERT INTO pricing_rules (rule_key,version,settings,reason) VALUES
            ('fees.electricity',1,'{"amount":2.50}','Initial electricity fee'),
            ('fees.water',1,'{"amount":2.50}','Initial water fee'),
            ('fees.mobile',1,'{"rate":0.015,"minimum":1.00}','Initial mobile fee'),
            ('fees.internet',1,'{"threshold":200.00,"lowerFee":2.00,"upperFee":4.00}','Initial internet fee'),
            ('commission',1,'{"rate":0.40}','Initial agent commission'),
            ('limits',1,'{"minimum":5.00,"maximum":10000.00,"basicDaily":5000.00,"verifiedDaily":30000.00,"velocityLimit":5,"windowSeconds":60,"blockSeconds":600}','Initial transaction limits'),
            ('promotions',1,'{"windows":[]}','No initial waivers');
        CREATE TRIGGER immutable_pricing_rules BEFORE UPDATE OR DELETE OR TRUNCATE ON pricing_rules
            FOR EACH STATEMENT EXECUTE FUNCTION paylink_prevent_posted_mutation();
        GRANT SELECT, INSERT ON pricing_rules TO paylink_api;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE pricing_rules;");
}
