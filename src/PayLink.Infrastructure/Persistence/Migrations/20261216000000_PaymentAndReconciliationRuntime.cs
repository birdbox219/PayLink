using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayLink.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PaymentAndReconciliationRuntime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccountReference",
                table: "payments",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BillerCode",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BillingPeriod",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "payments",
                type: "character(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "EGP");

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
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QuoteId",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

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
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceCode",
                table: "payments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "account_restrictions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedByActorId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_account_restrictions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_account_restrictions_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dispute_cases",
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
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispute_cases", x => x.DisputeId);
                });

            migrationBuilder.CreateTable(
                name: "idempotency_records",
                columns: table => new
                {
                    ActorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Operation = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    IntentFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    StatusCode = table.Column<int>(type: "integer", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Location = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ResponseBody = table.Column<string>(type: "text", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_idempotency_records", x => new { x.ActorId, x.Operation, x.IdempotencyKey });
                });

            migrationBuilder.CreateTable(
                name: "payment_attempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FundingWalletId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AttemptedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_attempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_payment_attempts_wallets_FundingWalletId",
                        column: x => x.FundingWalletId,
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
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_retry_schedules", x => new { x.PaymentReference, x.AttemptNumber });
                });

            migrationBuilder.CreateTable(
                name: "payment_state_transitions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SequenceNo = table.Column<int>(type: "integer", nullable: false),
                    FromState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ToState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EvidenceReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_state_transitions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "quotes",
                columns: table => new
                {
                    QuoteId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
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
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_quotes", x => x.QuoteId);
                    table.ForeignKey(
                        name: "FK_quotes_users_PayerId",
                        column: x => x.PayerId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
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
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FileId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RunId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Sha256Digest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PhysicalRowCount = table.Column<int>(type: "integer", nullable: false),
                    UniquePaymentCount = table.Column<int>(type: "integer", nullable: false),
                    AppliedCount = table.Column<int>(type: "integer", nullable: false),
                    DuplicateCount = table.Column<int>(type: "integer", nullable: false),
                    DiscrepancyCount = table.Column<int>(type: "integer", nullable: false),
                    MissingLocalPaymentCount = table.Column<int>(type: "integer", nullable: false),
                    DefinitiveAbsenceCount = table.Column<int>(type: "integer", nullable: false),
                    StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_runs", x => new { x.BillerCode, x.FileId });
                });

            migrationBuilder.CreateTable(
                name: "settlement_evidence_log",
                columns: table => new
                {
                    BillerCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FileId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    IsDefinitiveAbsence = table.Column<bool>(type: "boolean", nullable: false),
                    ExternalReference = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Principal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character(3)", maxLength: 3, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settlement_evidence_log", x => new { x.BillerCode, x.FileId, x.RowNumber, x.PaymentReference, x.IsDefinitiveAbsence });
                });

            migrationBuilder.CreateIndex(
                name: "IX_payments_FixedInvoice_Active",
                table: "payments",
                columns: new[] { "BillerCode", "InvoiceId", "BillingPeriod" },
                unique: true,
                filter: "\"InvoiceId\" IS NOT NULL AND \"BillingPeriod\" IS NOT NULL AND \"State\" IN ('FundsHeld', 'SentToBiller', 'Unknown', 'Completed')");

            migrationBuilder.CreateIndex(
                name: "IX_payments_State_CreatedAt",
                table: "payments",
                columns: new[] { "State", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_account_restrictions_UserId_Kind_RevokedAtUtc",
                table: "account_restrictions",
                columns: new[] { "UserId", "Kind", "RevokedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_dispute_cases_PaymentReference",
                table: "dispute_cases",
                column: "PaymentReference");

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_records_PaymentReference",
                table: "idempotency_records",
                column: "PaymentReference");

            migrationBuilder.CreateIndex(
                name: "IX_payment_attempts_FundingWalletId_AttemptedAtUtc",
                table: "payment_attempts",
                columns: new[] { "FundingWalletId", "AttemptedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_payment_retry_schedules_Status_DueAtUtc",
                table: "payment_retry_schedules",
                columns: new[] { "Status", "DueAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_payment_state_transitions_PaymentReference_SequenceNo",
                table: "payment_state_transitions",
                columns: new[] { "PaymentReference", "SequenceNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_quotes_PayerId_CreatedAtUtc",
                table: "quotes",
                columns: new[] { "PayerId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_discrepancies_PaymentReference",
                table: "reconciliation_discrepancies",
                column: "PaymentReference");

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_discrepancies_Status_OpenedAtUtc",
                table: "reconciliation_discrepancies",
                columns: new[] { "Status", "OpenedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_runs_RunId",
                table: "reconciliation_runs",
                column: "RunId",
                unique: true);

            migrationBuilder.Sql("""
                CREATE FUNCTION public.paylink_lock_wallet(p_wallet_id uuid)
                RETURNS void
                LANGUAGE plpgsql
                SECURITY DEFINER
                SET search_path = pg_catalog, pg_temp
                AS $wallet_lock$
                BEGIN
                    PERFORM 1 FROM public.wallets WHERE "Id" = p_wallet_id FOR UPDATE;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'Wallet not found' USING ERRCODE = 'P0002';
                    END IF;
                END;
                $wallet_lock$;
                REVOKE ALL ON FUNCTION public.paylink_lock_wallet(uuid) FROM PUBLIC;

                DO $role_grants$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'paylink_api') THEN
                        GRANT EXECUTE ON FUNCTION public.paylink_lock_wallet(uuid) TO paylink_api;
                        GRANT SELECT, INSERT, UPDATE ON payments, quotes, payment_retry_schedules, account_restrictions, reconciliation_runs, reconciliation_discrepancies, dispute_cases TO paylink_api;
                        GRANT SELECT, INSERT ON posting_accounts, journals, ledger_entries, idempotency_records, payment_state_transitions, payment_attempts, settlement_evidence_log TO paylink_api;
                    END IF;
                END;
                $role_grants$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION public.paylink_lock_wallet(uuid);");

            migrationBuilder.DropTable(
                name: "account_restrictions");

            migrationBuilder.DropTable(
                name: "dispute_cases");

            migrationBuilder.DropTable(
                name: "idempotency_records");

            migrationBuilder.DropTable(
                name: "payment_attempts");

            migrationBuilder.DropTable(
                name: "payment_retry_schedules");

            migrationBuilder.DropTable(
                name: "payment_state_transitions");

            migrationBuilder.DropTable(
                name: "quotes");

            migrationBuilder.DropTable(
                name: "reconciliation_discrepancies");

            migrationBuilder.DropTable(
                name: "reconciliation_runs");

            migrationBuilder.DropTable(
                name: "settlement_evidence_log");

            migrationBuilder.DropIndex(
                name: "IX_payments_FixedInvoice_Active",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "IX_payments_State_CreatedAt",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "AccountReference",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "BillerCode",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "BillingPeriod",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "ExternalReference",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "FirstUncertainAtUtc",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "InvoiceId",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "PricingVersion",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "QuoteId",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "RecipientPhone",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "RuleVersion",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "ServiceCode",
                table: "payments");
        }
    }
}
