using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PaymentRuntimeAndReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccountReference",
                table: "payments",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "BillerCode",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "BillingPeriod",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalReference",
                table: "payments",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "payments",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FirstUncertainAtUtc",
                table: "payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoiceId",
                table: "payments",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PricingVersion",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "QuoteId",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "RecipientPhone",
                table: "payments",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RuleVersion",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ServiceCode",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "daily_exposure_buckets",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ReservedAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ConsumedAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_exposure_buckets", x => new { x.UserId, x.BusinessDate });
                    table.ForeignKey(
                        name: "FK_daily_exposure_buckets_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "daily_exposure_reservations",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_exposure_reservations", x => x.PaymentId);
                    table.ForeignKey(
                        name: "FK_daily_exposure_reservations_payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_daily_exposure_reservations_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dispatch_work",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispatch_work", x => x.PaymentId);
                    table.ForeignKey(
                        name: "FK_dispatch_work_payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "fee_and_limit_configs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RuleKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ConfigJson = table.Column<string>(type: "jsonb", nullable: false),
                    EffectiveFrom = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EffectiveUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fee_and_limit_configs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "holds",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    QuoteId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WalletId = table.Column<Guid>(type: "uuid", nullable: false),
                    Total = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AuthorizationDate = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CapturedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_holds", x => x.PaymentId);
                    table.ForeignKey(
                        name: "FK_holds_payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_holds_wallets_WalletId",
                        column: x => x.WalletId,
                        principalTable: "wallets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_retry_schedules",
                columns: table => new
                {
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DueAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_retry_schedules", x => new { x.PaymentReference, x.AttemptNumber });
                });

            migrationBuilder.CreateTable(
                name: "payment_state_transitions",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    FromState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ToState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EvidenceRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_state_transitions", x => new { x.PaymentId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_payment_state_transitions_payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "payments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "quotes",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PayerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ServiceCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AccountReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    InvoiceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    BillingPeriod = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Principal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Fee = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Total = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Commission = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character(3)", maxLength: 3, nullable: false),
                    PricingVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RuleVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_quotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_quotes_users_PayerId",
                        column: x => x.PayerId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reconciliation_consumer_inbox",
                columns: table => new
                {
                    ConsumerName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EventId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_consumer_inbox", x => new { x.ConsumerName, x.EventId });
                });

            migrationBuilder.CreateTable(
                name: "reconciliation_discrepancies",
                columns: table => new
                {
                    ConflictKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ConflictType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EvidenceSourcesJson = table.Column<string>(type: "jsonb", nullable: false),
                    AssigneeActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ResolutionReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OpenedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ResolvedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_discrepancies", x => x.ConflictKey);
                });

            migrationBuilder.CreateTable(
                name: "reconciliation_runs",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FileId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Sha256Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SummaryJson = table.Column<string>(type: "jsonb", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_runs", x => x.RunId);
                });

            migrationBuilder.CreateTable(
                name: "refund_requests",
                columns: table => new
                {
                    DisputeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestedByActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Channel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RefundAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CashReturnStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RefundReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DecidedByActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DecisionReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_refund_requests", x => x.DisputeId);
                });

            migrationBuilder.CreateTable(
                name: "settlement_evidence",
                columns: table => new
                {
                    EvidenceKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FileId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settlement_evidence", x => x.EvidenceKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_payments_BillerCode_State_CreatedAt",
                table: "payments",
                columns: new[] { "BillerCode", "State", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_payments_FixedInvoice_Active",
                table: "payments",
                columns: new[] { "BillerCode", "InvoiceId", "BillingPeriod" },
                unique: true,
                filter: "\"InvoiceId\" IS NOT NULL AND \"BillingPeriod\" IS NOT NULL AND \"State\" IN ('FundsHeld', 'SentToBiller', 'Unknown', 'Completed')");

            migrationBuilder.CreateIndex(
                name: "IX_daily_exposure_reservations_UserId_BusinessDate_Status",
                table: "daily_exposure_reservations",
                columns: new[] { "UserId", "BusinessDate", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_dispatch_work_PaymentReference",
                table: "dispatch_work",
                column: "PaymentReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_dispatch_work_Status_LeaseUntil_CreatedAt",
                table: "dispatch_work",
                columns: new[] { "Status", "LeaseUntil", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_fee_and_limit_configs_Scope_RuleKey_Version",
                table: "fee_and_limit_configs",
                columns: new[] { "Scope", "RuleKey", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_holds_QuoteId",
                table: "holds",
                column: "QuoteId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_holds_WalletId",
                table: "holds",
                column: "WalletId");

            migrationBuilder.CreateIndex(
                name: "IX_payment_retry_schedules_Status_DueAtUtc",
                table: "payment_retry_schedules",
                columns: new[] { "Status", "DueAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_quotes_PayerId_CreatedAt",
                table: "quotes",
                columns: new[] { "PayerId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_discrepancies_Status_OpenedAtUtc",
                table: "reconciliation_discrepancies",
                columns: new[] { "Status", "OpenedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_runs_BillerCode_FileId",
                table: "reconciliation_runs",
                columns: new[] { "BillerCode", "FileId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_refund_requests_PaymentReference_Status",
                table: "refund_requests",
                columns: new[] { "PaymentReference", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_settlement_evidence_BillerCode_FileId",
                table: "settlement_evidence",
                columns: new[] { "BillerCode", "FileId" });

            migrationBuilder.CreateIndex(
                name: "IX_settlement_evidence_PaymentReference",
                table: "settlement_evidence",
                column: "PaymentReference");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        GRANT SELECT, INSERT, UPDATE ON
                            payments,
                            quotes,
                            holds,
                            dispatch_work,
                            payment_retry_schedules,
                            daily_exposure_buckets,
                            daily_exposure_reservations,
                            fee_and_limit_configs,
                            refund_requests,
                            reconciliation_runs,
                            reconciliation_discrepancies,
                            reconciliation_consumer_inbox
                        TO paylink_api;

                        GRANT SELECT, INSERT ON
                            payment_state_transitions,
                            settlement_evidence
                        TO paylink_api;

                        GRANT INSERT, UPDATE ON account_restrictions TO paylink_api;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "daily_exposure_buckets");
            migrationBuilder.DropTable(name: "daily_exposure_reservations");
            migrationBuilder.DropTable(name: "dispatch_work");
            migrationBuilder.DropTable(name: "fee_and_limit_configs");
            migrationBuilder.DropTable(name: "holds");
            migrationBuilder.DropTable(name: "payment_retry_schedules");
            migrationBuilder.DropTable(name: "payment_state_transitions");
            migrationBuilder.DropTable(name: "quotes");
            migrationBuilder.DropTable(name: "reconciliation_consumer_inbox");
            migrationBuilder.DropTable(name: "reconciliation_discrepancies");
            migrationBuilder.DropTable(name: "reconciliation_runs");
            migrationBuilder.DropTable(name: "refund_requests");
            migrationBuilder.DropTable(name: "settlement_evidence");

            migrationBuilder.DropIndex(name: "IX_payments_BillerCode_State_CreatedAt", table: "payments");
            migrationBuilder.DropIndex(name: "IX_payments_FixedInvoice_Active", table: "payments");

            migrationBuilder.DropColumn(name: "AccountReference", table: "payments");
            migrationBuilder.DropColumn(name: "BillerCode", table: "payments");
            migrationBuilder.DropColumn(name: "BillingPeriod", table: "payments");
            migrationBuilder.DropColumn(name: "ExternalReference", table: "payments");
            migrationBuilder.DropColumn(name: "FailureReason", table: "payments");
            migrationBuilder.DropColumn(name: "FirstUncertainAtUtc", table: "payments");
            migrationBuilder.DropColumn(name: "InvoiceId", table: "payments");
            migrationBuilder.DropColumn(name: "PricingVersion", table: "payments");
            migrationBuilder.DropColumn(name: "QuoteId", table: "payments");
            migrationBuilder.DropColumn(name: "RecipientPhone", table: "payments");
            migrationBuilder.DropColumn(name: "RuleVersion", table: "payments");
            migrationBuilder.DropColumn(name: "ServiceCode", table: "payments");
        }
    }
}
