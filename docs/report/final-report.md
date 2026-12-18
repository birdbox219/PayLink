# PayLink Phase 2 — Final Engineering Report

> **Export target:** Maximum **15 pages** PDF ([`PayLink-Phase2-Final-Report.pdf`](PayLink-Phase2-Final-Report.pdf)).  
> **Revision Date:** `2026-12-18` · **Branch / PR Baseline:** `main` (PR #105, PR #106, PR #107 verified on GitHub Actions).  
> **Status:** Full-stack backend, React frontend, observability overlay, security/privacy scans, upgrade & crash-recovery drills, k6 throughput benchmarks, CI gates, and VM deployment are complete and verified. Formal human UAT records in [`docs/release/results.csv`](../release/results.csv) remain `Pending` until executed by real participants.

---

## 1. Team Roles & Ownership

| Member | ID | Phase 2 Lead | Core Ownership |
|---|---|---|---|
| **Yehia Ashraf Esmat** | 20240665 | Architecture | Accounts & Wallet, Append-Only Ledger, Fees & Promotions, Auth/JWT, EF Migrations chain, Client Shell |
| **Mahmoud Elsayed Musa** | 20240548 | Quality & DevOps | Biller Catalog & Admin UI, Mock Billers (ElectroCo/AquaCo/TopUpNet), ElectroCo v2, Contract Tests, Video Editing & Submission |
| **Mostafa Mohamed Ahmed** | 20240596 | Requirements & Product | Notifications (SMS/Push/Retries), Outbox Publisher & RabbitMQ Broker, Integration Harness, CI >70% Gate, 100 req/s Load Test, Local Deploy & Cloud Comparison |
| **Fatma Abdallah Ashour** | 20242238 | Architecture | Payment Processing, Quotes & State Machine, Fraud Chain of Responsibility, Reconciliation & Discrepancies, Disputes, ADRs, Quality Analysis, Final PDF |

---

## 2. Architecture & Coordinated ADRs

PayLink uses a **hexagonal modular monolith** (`PayLink.Domain` → `PayLink.Application` → `PayLink.Infrastructure` / `PayLink.Api`) with one PostgreSQL 17 database and explicit module write boundaries:

- **ADR-001 (Modular Monolith First):** Keep Payment Processing, Accounts & Wallet, Fraud Checks, and Biller Catalog in one ACID transaction boundary initially, and extract Notifications and Reconciliation behind RabbitMQ once identical in-process behavior passes acceptance tests. (Alternative rejected: microservices from day one, which turns atomic hold/capture into distributed sagas.)
- **ADR-002 (Module-Owned Data & Financial Writes):** Each module owns its tables and write ports. Only Accounts & Wallet appends balanced ledger lines (`Available`/`Held` derived, never mutable columns). Only Payment Processing advances `Payment` state (`Initiated`, `FundsHeld`, `SentToBiller`, `Unknown`, `Completed`, `Rejected`, `Failed`, `Refunded`). Reconciliation submits normalized evidence through `PaymentEvidenceProcessor` and never mutates balances or terminal states.
- **ADR-003 (In-Process Commands & Broker-Backed Committed Events):** Synchronous commands invoke owning module ports; external biller I/O executes **after** the `FundsHeld` commit and outside wallet locks; committed outcomes and `SettlementFileReadyEvent` are delivered via a transactional outbox and deduplicated by `ReconciliationWorkerConsumer` (`IReconciliationConsumerInbox`).

### Architecture Styles

| Style | How it appears in PayLink | Evidence |
|---|---|---|
| **Layered (N-tier)** | Primary structure: `Domain` → `Application` → `Infrastructure` / `Api`, with controllers → application services → stores → EF Core → PostgreSQL. | `src/PayLink.Domain`, `Application`, `Infrastructure`, `Api`; [ADR-001](../adr/001-modular-monolith.md) |
| **Client-Server** | React/TypeScript multi-page client (`clients/paylink`) → ASP.NET Core API over same-origin HTTP proxy; API acts as client of PostgreSQL and mock billers. | `clients/paylink/src/`, `src/PayLink.Api/Controllers/`, `compose.yaml` |
| **Messaging** | RabbitMQ broker: transactional outbox → `OutboxPublisherProcessor` → `RabbitMqEventPublisher` → durable queues (`paylink.notifications`), retry/DLQ → consumer inbox. | `PostgresOutboxAndInbox.cs`, `RabbitMqMessaging.cs`, `MessagingWorkers.cs` |
| **Publish-Subscribe** | Topic exchange `paylink.events` with routing keys `payment.completed` / `payment.failed`; decoupled subscriber `PaymentOutcomeEventConsumer` deduplicates deliveries. | `RabbitMqMessaging.cs`, `PaymentOutcomeEventConsumer.cs` |
| **Web Services** | OpenAPI-documented REST/JSON API; ElectroCo v1/v2 REST, AquaCo SOAP-style XML, and TopUpNet async REST adapters; signed webhook intake & CSV settlement. | `Controllers/`, `BillerIntegration/`, `mocks/PayLink.MockBillerHost/` |

### Quality Attributes Summary (Performance, Availability, Modifiability)
- **Performance (verified via k6 + OpenTelemetry on live Docker stack):** Wallet locks cover only quote/fraud/hold commit; biller HTTP dispatch executes post-commit. Instrumented benchmarks (`docs/release/evidence/performance.md`): **Sustained 6,000/6,000 completed in 60s** (100 payments/sec target met, `0` failed/dropped, `p95 = 97.80 ms`); **Stress 5,299/5,299 completed** (`p95 = 80.52 ms`); prior **30-minute soak 1,800/1,800 completed** (`0` HTTP failures, `0` invariant violations).
- **Availability:** Live biller timeouts (10s) move `SentToBiller -> Unknown` with `P + F` held and persisted `+1, +5, +15` min status checks. Exhausted retries or partial/invalid settlement files never release funds. Database outage fails `/health/ready` (`503`); RabbitMQ outage leaves API accepting traffic with visible outbox backlog (`paylink_outbox_pending` in OpenTelemetry `/metrics`).
- **Modifiability:** Pure Domain/Application core (`0` ASP.NET/EF dependencies), State and Chain of Responsibility patterns, Adapter/Factory for biller protocols, and inbox-guarded broker extraction. Full trade-off analysis in [`docs/design/quality-attributes-analysis.md`](../design/quality-attributes-analysis.md).

---

## 3. Design Pattern Catalogue Summary

Full before/after code excerpts, AI prompts, and critiques for all five patterns are documented in [`docs/design/pattern-catalogue.md`](../design/pattern-catalogue.md):

| Pattern | Owner | Problem Solved & AI Critique Highlights | Folder Mapping |
|---|---|---|---|
| **State** | Fatma | Enforces the 8-state payment lifecycle (`IPaymentState` singletons) and atomic `FailAndRelease`; critiqued AI draft to keep terminal `Completed` immutable during post-completion disputes and reject timeout auto-refunds. | `src/PayLink.Domain/Payments/PaymentState.cs`, `Payment.cs` |
| **Chain of Responsibility** | Fatma | Orders pre-hold risk rules (`AccountRestriction -> Velocity -> PrincipalBounds -> DailyExposure`); critiqued AI draft so idempotency replays bypass the chain and retried requests do not extend active 10-minute cooldowns. | `src/PayLink.Domain/FraudChecks/FraudCheckChain.cs` |
| **Strategy** | Yehia | Pluggable `IFeeStrategy` records (`FixedFeeStrategy`, `PercentageFeeStrategy`, `TieredFeeStrategy`) combined with UTC promo windows and `40%` commission; critiqued AI float draft to round `decimal` once `AwayFromZero` and validate schedules. | `src/PayLink.Domain/Fees/FeePolicy.cs`, `PercentageFee.cs` |
| **Adapter** | Mahmoud | Translates ElectroCo v1/v2 (piasters + HMAC headers), AquaCo SOAP XML, and TopUpNet async webhooks into unified `IBillerAdapter` outcomes; removed automatic HTTP POST pay retries to prevent duplicate settlement. | `src/PayLink.Infrastructure/BillerIntegration/{ElectroCo,AquaCo,TopUpNet}/` |
| **Factory** | Mahmoud | Resolves configured adapter names (`IsRegistered` / `Create`) dynamically in `BillerAdapterFactory` so adding a provider touches only `BillerIntegration` registration and catalog config (`HC-08`). | `src/PayLink.Infrastructure/BillerIntegration/BillerAdapterFactory.cs` |

---

## 4. Test & Coverage Results (`NFR-06` & Hard Cases)

### Automated CI Verification Summary
- **.NET Suite ([CI run `50285657749`](https://github.com/birdbox219/PayLink/actions/runs/50285657749)):** **154 Domain + 109 Integration tests passed (263 total), zero failures and zero skips** against migrated PostgreSQL 17 under restricted `paylink_api` role checks.
- **Coverage (`NFR-06`):** **82.67% `PayLink.Domain` line coverage** (exceeds the enforced `>70%` CI gate).
- **Frontend, Contract & Browser Accessibility:** **19/19 Vitest unit tests** + production Vite build (`clients/paylink`), **185 OpenAPI contract checks** (`tests/e2e/contract.py`), and multi-role **Chromium Playwright + `axe-core` WCAG 2.1 AA** runs (`tests/e2e/journeys.py` at `360px` & `1366px`).
- **Security & Operations Drills:** Secret hygiene, NuGet & `npm` vulnerability scans (`0` high/critical), passive header/auth/exposure scan (`security-scan.py`), log/dump/MQ privacy scan (`check-privacy.sh`), live secret rotation (`rotate-secrets.sh`), populated-DB upgrade (`upgrade.sh`), API `SIGKILL` crash recovery (`crash-window.sh`), and broker/provider fault drill (`faults.sh`).
- **TDD Evidence:** `3b33622` (Red: `NotImplementedException` stubs) → `959a334` (Green: `IdempotentPaymentCreator`, `SettlementFileValidator`, `PaymentEvidenceProcessor`, `SettlementFileReconciliationService`) → Domain suite green.

### Hard Cases Matrix (`HC-01` – `HC-08`)

| Case | Scenario | Verification Evidence |
|---|---|---|
| **HC-01** | Duplicate/concurrent submit with same key | Original `202` replay & `409` on changed intent verified in `PaymentCreationIdempotencyTests`, `PaymentRuntimeIntegrationTests`, and Playwright `journeys.py`. |
| **HC-02** | ElectroCo 12s timeout | Transitions at 10s to `Unknown` keeping `P + F` held, then recovers via `+1/+5/+15` check (`Ac11CrashAfterProviderCommitRecoversViaStatusCheckWithSingleCapture`). |
| **HC-03** | AquaCo error refusal | Transitions `Failed -> Refunded`, releases full hold once, notifies buyer (`PaymentRuntimeIntegrationTests`, `AquaCoContractTests`, Playwright). |
| **HC-04** | Concurrent balance race | Database hold lock allows only one payment to reserve funds while the second declines (`Rejected`), preventing negative balances (`LedgerJournalIntegrationTests`). |
| **HC-05** | SMS provider down (`503`) | Payment completes unaffected; outbox retries SMS delivery 3 times then marks undelivered while push succeeds (`NotificationsIntegrationTests`, `faults.sh`). |
| **HC-06** | Duplicate TopUpNet success callback | Callback inbox deduplicates replay with one capture, one `40%` agent commission, and one logical receipt (`TopUpNetContractTests`, `crash-window.sh`). |
| **HC-07** | Settlement claims `paid` on failed tx | Signed SHA-256 settlement flags discrepancy for Support while preserving terminal state and zero second capture (`PaymentRuntimeIntegrationTests`, `journeys.py`). |
| **HC-08** | New biller & ElectroCo v2 | Adapter Factory registers new adapters cleanly (`BillerCatalogApiTests`) and `ElectroCoV2Adapter` passes piaster/HMAC contracts (`ElectroCoV2ContractTests`). |

---

## 5. CI/CD Pipeline, ElectroCo v2 & Deployment Comparison

- **CI/CD Pipeline (`.github/workflows/ci-cd.yml`):** Five automated jobs gate every PR: `build-lint-test` (formatting, Release build, PostgreSQL 17 migrations, `paylink_api` least-privilege checks, `263` tests, `>70%` coverage gate), `client` (`npm ci`, Vite build, `19` Vitest tests), `security` (secret & NuGet/`npm` audits), `docker-verify` (Compose stack, OpenAPI contract check, Playwright + `axe-core`, security headers, privacy scan, backup/restore drill), and `ops-rehearsals` (`upgrade.sh`, `rotate-secrets.sh`, `crash-window.sh`, `faults.sh`).
- **Local Rollout, Monitoring & Rollback:** `scripts/deploy.ps1 -Prune` / `scripts/deploy.sh` stage and deploy commits via SSH cleanly onto `birdbox` (`paylink-smoke`), preserving PostgreSQL volumes and running health probes (`/health/live`, `/health/ready`, `/api/system/info`, `/openapi/v1.json`, web root). `compose.observability.yaml` adds Prometheus alerts, Alertmanager, Loki logs, and Grafana dashboards; [`docs/release/readiness.md`](../release/readiness.md) documents image pinning and backup/gap rollback.
- **ElectroCo v2 Evidence (`NFR-04`):** Delivered behind unchanged `IBillerAdapter` in `ElectroCoV2Adapter.cs` with isolated config in `Program.cs`, `compose.yaml`, and mock handler `ElectroCoRoutes.cs` (converting `350.00 EGP` to `35000` piasters and signing requests via HMAC-SHA256) with zero edits to Payments, Wallet, Fraud, Fees, or React UI.

### Local vs Cloud Deployment Comparison

| Criterion | Local Docker Compose / Team VM *(Implemented)* | Option A: Cloud Virtual Machine (AWS EC2 / Azure VM) | Option B: Managed Containers + DB (Azure Container Apps / AWS ECS + RDS) |
|---|---|---|---|
| **Estimated Monthly Cost** | **$0 / month** (existing workstation or team VM; local disk & power only). | **~$60–$120 / month** (`2–4 vCPU, 4–8 GB` Linux VM + block volume + static IP/TLS). | **~$180–$350+ / month** (managed containers + Multi-AZ Postgres 17 + managed RabbitMQ + ingress). |
| **Scaling** | **Vertical only** on one host; benchmarked locally to **100+ req/s (`6,000/60s`)**; single point of failure. | **Manual vertical resize** or multi-VM behind a load balancer; DB stays single-node unless split. | **Auto-scaling** API/workers on CPU or RabbitMQ depth plus managed Multi-AZ Postgres failover/read replicas. |
| **Risk & Reliability** | **Highest production risk** (single host reboot, disk failure, or manual ops outage); ideal for dev/CI/grading. | **Medium risk** (cloud SLA + automated snapshots, but team owns OS patching, TLS, DB tuning, failover). | **Lowest infra risk** (managed PITR backups, zero-downtime rolling deploys, secret stores); higher cost & lock-in. |
| **Best Fit** | Course delivery, CI verification, local staging, and reproducible grading. | Budget-constrained early pilot with small operations team. | Production fintech scale requiring strict uptime and regulatory controls. |

---

## 6. AI Collaboration Lessons & Prompt-Log Analysis

- **Prompt-Log Totals ([`docs/Prompt-log.md`](../Prompt-log.md)):** **13 recorded entries** across both phases — **8 Phase 1 entries** (Mahmoud, Yehia, Mostafa, Fatma covering design audit, ledger critique, SRS clarification, PlantUML & ERD fixes) and **5 Phase 2 entries** documenting AI suggestions rejected or fixed with technical rationale:
  1. Payment idempotency returning live status instead of the persisted original `202` creation response.
  2. Settlement reconciliation auto-refunding `Unknown` payments on partial CSV uploads.
  3. Payment State pattern separating `Failed` and `Refunded` into non-atomic transitions.
  4. Fraud Chain running velocity before active blocks and extending cooldowns on retries.
  5. Discrepancy resolution mutating wallet balances or overwriting terminal `Completed` states.
- **Key Lessons Learned:**
  1. AI defaults to optimistic UX heuristics (auto-refund on missing CSV rows, live status replay) that violate financial invariants unless constrained by explicit SRS rules and Red-first TDD tests.
  2. Clean OOP patterns (`State`, `Chain of Responsibility`, `Strategy`, `Adapter`, `Factory`) organize domain logic cleanly, while human engineering review remains essential to align them with ACID transactions, wallet row locks, optimistic concurrency (`If-Match`), and idempotency boundaries.
  3. Writing failing tests first caught subtle edge cases early (over-precise `350.000` EGP rejection, `Africa/Cairo` DST boundaries, and crash-after-commit recovery without duplicate capture).
