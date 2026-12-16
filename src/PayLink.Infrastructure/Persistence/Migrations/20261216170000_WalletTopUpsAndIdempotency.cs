using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WalletTopUpsAndIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "top_ups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Reference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TargetWalletId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceFloatId = table.Column<Guid>(type: "uuid", nullable: true),
                    Method = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character(3)", maxLength: 3, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    GatewayRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    JournalId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_top_ups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_top_ups_journals_JournalId",
                        column: x => x.JournalId,
                        principalTable: "journals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_top_ups_wallets_SourceFloatId",
                        column: x => x.SourceFloatId,
                        principalTable: "wallets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_top_ups_wallets_TargetWalletId",
                        column: x => x.TargetWalletId,
                        principalTable: "wallets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_top_ups_GatewayRef",
                table: "top_ups",
                column: "GatewayRef",
                unique: true,
                filter: "\"GatewayRef\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_top_ups_JournalId",
                table: "top_ups",
                column: "JournalId",
                unique: true,
                filter: "\"JournalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_top_ups_Reference",
                table: "top_ups",
                column: "Reference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_top_ups_SourceFloatId",
                table: "top_ups",
                column: "SourceFloatId");

            migrationBuilder.CreateIndex(
                name: "IX_top_ups_TargetWalletId",
                table: "top_ups",
                column: "TargetWalletId");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        GRANT SELECT, INSERT ON top_ups TO paylink_api;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "top_ups");
        }
    }
}
