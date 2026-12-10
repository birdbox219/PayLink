using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialBillerCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "billers",
                columns: table => new
                {
                    Code = table.Column<string>(type: "text", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Adapter = table.Column<string>(type: "text", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_billers", x => x.Code);
                });

            migrationBuilder.CreateTable(
                name: "catalog_audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Subject = table.Column<string>(type: "text", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    Snapshot = table.Column<string>(type: "text", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_catalog_audit", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "biller_services",
                columns: table => new
                {
                    BillerCode = table.Column<string>(type: "text", nullable: false),
                    Code = table.Column<string>(type: "text", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    InquiryMode = table.Column<string>(type: "text", nullable: false),
                    Minimum = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Maximum = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    InputFields = table.Column<string>(type: "jsonb", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_biller_services", x => new { x.BillerCode, x.Code });
                    table.ForeignKey(
                        name: "FK_biller_services_billers_BillerCode",
                        column: x => x.BillerCode,
                        principalTable: "billers",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "billers",
                columns: new[] { "Code", "Active", "Adapter", "Name", "Version" },
                values: new object[,]
                {
                    { "aquaco", true, "AquaCo", "AquaCo", 1L },
                    { "electroco", true, "ElectroCo", "ElectroCo", 1L },
                    { "topupnet", true, "TopUpNet", "TopUpNet", 1L }
                });

            migrationBuilder.InsertData(
                table: "biller_services",
                columns: new[] { "BillerCode", "Code", "Active", "InputFields", "InquiryMode", "Maximum", "Minimum", "Name", "Version" },
                values: new object[,]
                {
                    { "aquaco", "water", true, "[{\"Name\":\"account\",\"Type\":\"text\",\"Required\":true}]", "live", 10000m, 5m, "Water bills", 1L },
                    { "electroco", "electricity", true, "[{\"Name\":\"meter\",\"Type\":\"text\",\"Required\":true}]", "live", 10000m, 5m, "Electricity bills", 1L },
                    { "topupnet", "mobile", true, "[{\"Name\":\"phone\",\"Type\":\"phone\",\"Required\":true}]", "declared", 10000m, 5m, "Mobile top-up", 1L }
                });

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        GRANT SELECT, INSERT, UPDATE ON billers, biller_services TO paylink_api;
                        GRANT INSERT ON catalog_audit TO paylink_api;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "biller_services");

            migrationBuilder.DropTable(
                name: "catalog_audit");

            migrationBuilder.DropTable(
                name: "billers");
        }
    }
}
