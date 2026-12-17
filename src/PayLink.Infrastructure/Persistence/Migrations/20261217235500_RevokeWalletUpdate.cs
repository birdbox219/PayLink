using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PayLinkDbContext))]
[Migration("20261217235500_RevokeWalletUpdate")]
public sealed class RevokeWalletUpdate : Migration
{
    // paylink_lock_wallet already acquires the row lock without direct write access.
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE UPDATE ON public.wallets FROM paylink_api;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT UPDATE ON public.wallets TO paylink_api;");
}
