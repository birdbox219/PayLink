using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PayLinkDbContext))]
[Migration("20261217000000_PaymentWalletLockGrant")]
public sealed class PaymentWalletLockGrant : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT UPDATE ON wallets TO paylink_api;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE UPDATE ON wallets FROM paylink_api;");
}
