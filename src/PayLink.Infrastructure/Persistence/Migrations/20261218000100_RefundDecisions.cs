using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RefundDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_dispute_cases_PaymentReference",
                table: "dispute_cases");

            migrationBuilder.AddColumn<string>(
                name: "CashReturnReference",
                table: "dispute_cases",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FundingBasis",
                table: "dispute_cases",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_dispute_cases_PaymentReference",
                table: "dispute_cases",
                column: "PaymentReference",
                unique: true,
                filter: "\"Status\" IN ('Pending', 'Approved')");

            migrationBuilder.CreateIndex(
                name: "IX_dispute_cases_RefundReference",
                table: "dispute_cases",
                column: "RefundReference",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_dispute_cases_PaymentReference",
                table: "dispute_cases");

            migrationBuilder.DropIndex(
                name: "IX_dispute_cases_RefundReference",
                table: "dispute_cases");

            migrationBuilder.DropColumn(
                name: "CashReturnReference",
                table: "dispute_cases");

            migrationBuilder.DropColumn(
                name: "FundingBasis",
                table: "dispute_cases");

            migrationBuilder.CreateIndex(
                name: "IX_dispute_cases_PaymentReference",
                table: "dispute_cases",
                column: "PaymentReference");
        }
    }
}
