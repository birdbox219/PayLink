# PayLink — Project Structure and Solution

**Design baseline · 21 November 2026**  
This document specifies where PayLink's code belongs, how its components communicate, and how the team will build and deploy them. The [requirements specification](requirements.md) defines observable behavior and acceptance criteria; the [PlantUML design pack](design/README.md) models that behavior. The [starter API and Compose instructions](../README.md) cover the current scaffold. The layout below also includes planned projects, migrations and CI.

Phase 2 decisions are coordinated in the [ADR index](adr/README.md). **As of 2026-12-13**, the API has registration, sessions, KYC, wallet/payment reads, biller catalog, and callback intake. The Domain/Application layer contains payment authorization, fraud checks, dispatch/retry, reconciliation, and disputes. The payment controller is read-only; payment creation, durable ledger writes and dispatch, and callback-to-settlement wiring remain open. The rest of this document describes the target design. See the [engineering report](report/final-report.md) for the evidence and release gaps.

## 1. Repository layout

```text
PayLink/
├── PayLink.slnx                       # .NET 10 solution; use this name in CI and Docker
├── global.json                        # Pin the team's .NET 10 SDK feature band
├── .config/dotnet-tools.json          # Pinned EF Core CLI for migrations
├── .github/workflows/ci-cd.yml
├── .env.example                       # Variable names and non-secret local defaults
├── .paylink.env.example               # Remote-host deploy settings template for scripts/
├── .dockerignore
├── Dockerfile                         # Multi-stage API build
├── compose.yaml
├── scripts/                           # deploy.ps1, deploy.sh and tunnel.ps1 helpers
├── README.md                          # Quick start, health, Swagger and rollback
├── src/
│   ├── PayLink.Domain/                # SharedKernel/Money and business modules
│   ├── PayLink.Application/           # Use cases, ports, DTOs and event contracts
│   ├── PayLink.Infrastructure/        # Persistence, biller adapters and worker plumbing
│   │   └── Persistence/Migrations/    # Reviewed EF Core migrations and model snapshot
│   ├── PayLink.Api/                   # Controllers, authentication and composition root
│   ├── PayLink.Notifications.Worker/  # Phase 2 broker consumer and delivery host
│   └── PayLink.Reconciliation.Worker/ # Phase 2 settlement ingestion host
├── clients/paylink/                   # React + TypeScript web client and Capacitor shell
├── mocks/
│   ├── Dockerfile                     # One image reused by isolated provider instances
│   └── PayLink.MockBillerHost/
├── tests/
│   ├── PayLink.Domain.Tests/
│   ├── PayLink.Integration.Tests/
│   └── load/                          # Reproducible workload and seed for SRS §8
└── docs/
    ├── requirements.md
    ├── project-structure-and-solution.md
    ├── design/                        # Six editable PlantUML diagrams and index
    ├── adr/                           # Architecture, communication and data ownership
    └── prompt-log.md                  # Actual prompts, decisions and corrections
```

Keep the initial four production projects together in one solution. Add a module folder within a layer only when that layer owns code for the module. Add workers as executable hosts when extracting them in Phase 2; a business module does not need a container of its own.

## 2. Build boundaries

| Project | References | Owns |
|---|---|---|
| `PayLink.Domain` | No other PayLink project | Money, payment states, quote and ledger invariants, fee policies. No HTTP, EF or clock access. |
| `PayLink.Application` | Domain | Authorization, funding, settlement, reconciliation commands; interfaces for time, posting, provider calls and events. Coordinates the transaction; no provider DTOs. |
| `PayLink.Infrastructure` | Application, Domain | EF Core 10 + Npgsql for PostgreSQL 17; `PayLinkDbContext`, migrations, HTTP resilience, durable dispatch, provider adapters, file parsing, outbox/inbox. |
| `PayLink.Api` | Application, Infrastructure | ASP.NET Core 10 controllers, authentication/authorization, Problem Details, OpenAPI with local Swagger UI, health endpoints and dependency injection. Controllers do not calculate fees or post journals. |
| Worker hosts | Application, Infrastructure | Compose the same business ports with a broker and background processors. Workers do not gain permission to edit payment states or balances directly. |
| `PayLink.Domain.Tests` | Domain, Application | xUnit tests with deterministic time; no database or network. |
| `PayLink.Integration.Tests` | Api, Infrastructure | API host, Testcontainers PostgreSQL, migrations, mock contracts, concurrency, crash recovery and worker replay. |
| Client / mock host | Public API / provider contracts respectively | The client consumes the API; the mock host implements external protocols independently of PayLink's domain classes. |

### Where to put a feature

| Module slice | Decision or data it owns | Example change |
|---|---|---|
| Accounts & Wallet | Identity, KYC, restrictions, float, journals, top-ups and refund cases | Cash-in transfers float to a customer with one balanced journal. |
| Biller Catalog | Active providers/services, input definitions, amount bounds | Disable new sales while preserving in-flight settlement. |
| Fees & Commissions | Versioned pricing strategies and promotions | Change a mobile fee without repricing an existing reservation. |
| Fraud Checks | Chain for block, velocity, principal bounds and daily exposure | Count a sixth distinct attempt, not a same-key replay. |
| Payment Processing | Quote consent, idempotent command, payment state and durable dispatch | Apply positive or negative evidence and request the corresponding posting. |
| Biller Integration | Adapter factory, protocol mapping, provider isolation and status lookup | Implement ElectroCo v2 in `PayLink.Infrastructure/BillerIntegration/ElectroCo/` and its configuration; change only its mock/fixtures for verification. |
| Notifications | Destinations, templates, logical deliveries and attempts | Retry failed SMS without repeating successful push. |
| Reconciliation | File manifests, coverage checks, matching, discrepancies | Submit evidence to Payment Processing; a discrepancy resolution is not a ledger adjustment. |

## 3. Financial write path

The [payment sequence](design/03-sequence-pay-bill.puml), [release sequence](design/04-sequence-refund-failed-payment.puml) and [state diagram](design/05-state-payment.puml) define three distinct commit boundaries:

1. **Authorize and reserve.** Authenticate, claim `(actor, operation, idempotency key)` and compare the canonical intent hash. Identical replay returns the stored creation response; mismatched intent returns `409`. Under the funding-wallet lock, validate the bound quote, fixed-invoice uniqueness, restrictions, balance and limits. On success, commit quote consumption, `FundsHeld`, the hold journal, dispatch work, audit and the original `202` response together.
2. **Dispatch after commit.** Claim work with a lease and record the stable provider reference and `SentToBiller` before transmitting principal. Do not hold database locks across HTTP or file I/O. Recover an ambiguous send by querying that reference; do not let a generic HTTP retry issue a second purchase. An “accepted” response is not a capture.
3. **Settle from evidence.** Serialize competing callbacks, status results and settlement evidence per payment. Success captures once. A proven refusal records `Failed → Refunded` and releases the full hold in one transaction. Ambiguity retains the hold in `Unknown`. Commit all resulting ledger entries, transitions, audit and outbox together. An approved dispute after completion uses a **separate compensating journal**; it never reopens `Completed`.

**Money example:** on a direct EGP 350.00 electricity bill, reserve 352.50, send 350.00 to the mock, and recognize the 2.50 fee only at capture. Represent amounts with .NET `decimal` and PostgreSQL `numeric(18,2)`; reject over-precision at the API rather than rounding the user's input. Round calculated fee components once, away from zero at a midpoint. With a percentage fee, `105.00 × 0.015` posts as `1.58`. Currency-mismatched arithmetic must fail.

## 4. Persistence and migrations

Use the [logical ER diagram](design/06-er-database.puml) as the model for migrations. The original 15 tables are the starting inventory, not a complete ledger: a wallet-only entry cannot represent biller payables or fee income.

| Foundation records | Mapping and constraint that must survive migration |
|---|---|
| `Users`, `Wallets`, `LedgerEntries` | Unique normalized identity and wallet per owner/currency. Add `PostingAccounts` for Available, Held and system accounts, and `Journals` for atomic balanced groups. No mutable wallet balance columns; no application UPDATE/DELETE on posted lines. |
| `Billers`, `FeeAndLimitConfigs` | Independent service definitions and disable flags. Keep immutable rule versions/effective dates, not just the current JSON. |
| `Payments`, `PaymentStateTransitions`, `PaymentRetrySchedules`, `IdempotencyRecords` | Unique public reference; ordered history and durable due times. Key uniqueness is **per actor and operation**, never global on Payments. Add quotes, invoices, holds, dispatch work and callback deduplication. |
| `RefundRequests`, `NotificationDeliveries` | One full compensation per approved payment; no second posting on duplicate approval. Unique logical delivery per event/channel/destination; separate delivery attempts. |
| `ReconciliationRuns`, `ReconciliationDiscrepancies` | Persist file identity, digest, validated coverage, rows and evidence. Preserve absence as null rather than a zero amount. |
| `AuditLogs`, `OutboxMessages` | Record actor/job, reason, correlation and business reference in the originating transaction. Add leases and consumer inbox records for safe replay. |

Index wallet posting-account lookups and ledger lines by account; index payments by wallet/business date, and outstanding jobs by status/due time. Protect fixed invoices with a unique active-or-completed invoice constraint even when two wallets use different quotes. Serialize concurrent wallet mutations in a consistent order and check invariants at commit against real PostgreSQL.

**Migration workflow:** keep the EF CLI, EF Core Design package and Npgsql provider on compatible pinned versions. Generate reviewed migrations in Infrastructure with Api as the startup project:

```sh
dotnet tool restore
dotnet ef migrations add InitialSchema --project src/PayLink.Infrastructure --startup-project src/PayLink.Api --output-dir Persistence/Migrations
```

Run migration as a single deployment step with a schema-owner credential **before** API readiness. The API uses a lower-privilege account; multiple API replicas must not race to migrate at startup. CI must exercise both an empty database and an upgrade from a seeded prior schema, preserving payment references and journal sums.

## 5. Runtime topology

| Compose service | Phase | Contract |
|---|---|---|
| `postgres` | Foundation | PostgreSQL 17, named data volume, `pg_isready` probe. Connect via service DNS on 5432. |
| `paylink-api` | Foundation | Host `localhost:8080`. `/api/system/info` reports build metadata; `/swagger` exposes the local API document. `/health` checks readiness, including migrated schema. `/health/ready` retains that meaning; `/health/live` checks the API process independently. |
| `electroco-mock` | Foundation → final | `BILLER_MODE=ElectroCo`, host 5001. REST inquiry/pay/status. Final contract includes delay controls, replay-safe references and signed v2 requests in integer piasters. |
| `aquaco-mock` | Foundation → final | `BILLER_MODE=AquaCo`, host 5002. SOAP/XML inquiry/pay/status, 2–4s nominal latency and explicit business refusals. |
| `topupnet-mock` | Foundation → final | `BILLER_MODE=TopUpNet`, host 5003. REST acceptance followed by a signed asynchronous success/failure; configurable duplicate and late delivery. |
| NetCo batch exchange | Final, Should | Sealed daily export and next-day result files via a mounted exchange or mock. No live inquiry or pay endpoint. |
| Notifications and Reconciliation workers + RabbitMQ | Phase 2 evolution | Independent consumers with durable queues, consumer deduplication and observable retry/dead-letter state. |
| Web client | Final | React/TypeScript calls the same API as the Capacitor client; display the returned fee and state rather than calculating either locally. |

Build the API and mock host with multi-stage .NET 10 Dockerfiles and non-root runtime users. Provide a Dockerfile for each additional runnable project. Each mock instance exposes only its selected provider contract and its own health check. Use Compose service names internally (`http://electroco-mock:8080`, for example); host ports are for developers. Inject credentials and signing keys through local environment or deployment secrets; do not embed them in images, sample values used for deployment, or logs.

**Evolution path:** first run application handlers and the durable outbox in the modular monolith. Then move delivery and file comparison behind broker-backed workers. Publish committed events at least once; acknowledge only after durable handling. If the broker is unavailable, confirmed payments remain committed and backlog is observable. If PostgreSQL is unavailable, the API is not ready for financial commands. The same financial acceptance cases apply before and after extraction.

## 6. Build, verification and release

For the initial scaffold use `dotnet new sln -n PayLink --format slnx`. Target `net10.0` throughout: class libraries for Domain/Application/Infrastructure, a controller-based `webapi` for Api, and `xunit` for the two test projects. Register projects in `PayLink.slnx` and use the reference directions in §2. The API Docker build can restore the API project and its referenced projects; if restoring the solution instead, copy every referenced project file and restore input before running restore.

| Gate | Required evidence |
|---|---|
| `build-lint-test` | On push/PR: verify formatting, build Release, start and migrate a disposable PostgreSQL 17 database, run the full test suite, and publish test and coverage output. A skip fails the job. The coverage threshold and prior-schema upgrade check are still open. |
| `docker-verify` | Build and start a disposable Compose stack, then check API readiness, system info, and OpenAPI. Capture diagnostics on failure. This job does not run the migration suite, verify each mock, or perform a synthetic payment. |
| Final verification | Run **both** test projects. Gate domain line coverage **above 70%**; a published summary alone is not a gate. Automate all eight hard cases in SRS §9, provider contract tests and deployment smoke checks. Record the §8 load-test results, including completed throughput. |
| Local deployment from `main` | On the persistent local target, take a backup, apply compatible migrations, deploy identified image revisions and verify readiness plus a synthetic payment. Record deployed versions. A hosted CI smoke run is not this deployment. |
| Rollback | Redeploy the previous compatible image set and recheck readiness and the existing payment reference. Keep data volumes. If schema changes prevent rollback, halt writes and follow the restore/reconciliation procedure before resuming dispatch. |

After implementation and local configuration, the README's two-command smoke path **from a clean checkout** should be:

```sh
docker compose up --build -d
curl --fail http://localhost:8080/health
```

For `phase-1`, require one teammate's approval and passing `build-lint-test` and `docker-verify` on protected `main`; give the instructor and TAs access to the private repository. Tag the actual verified commit containing requirements, editable diagrams, prompt log and foundation. For `final`, retain the ADRs, test and coverage reports, ElectroCo change diff, deployment/rollback evidence and the tagged working system.
