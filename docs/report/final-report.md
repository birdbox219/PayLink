# PayLink Phase 2 — Final Engineering Report

> **Export target:** Maximum **15 pages** PDF (print at 10pt, 0.6in margins).  
> **Status (2026-12-13):** Phase 2 integration. Auth, catalog, callback intake, and database-backed tests are verified. Payment runtime wiring, full-stack hard cases, and release evidence are still open. Unfilled sections are marked `[TEAM INPUT]`.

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

Mapped against the ten styles in *Software Architecture Styles & Patterns*, PayLink uses these five styles:

| Style | How it appears in PayLink | Evidence |
|---|---|---|
| **Layered (N-tier)** | Primary structure: `Domain` → `Application` → `Infrastructure` / `Api`, with controllers → application services → stores → EF Core → PostgreSQL. ADR-001 calls it a hexagonal modular monolith "inside the layered solution". | `src/PayLink.Domain`, `src/PayLink.Application`, `src/PayLink.Infrastructure`, `src/PayLink.Api`; [ADR-001](../adr/001-modular-monolith.md) |
| **Client-Server** | Browser/React component (`clients/paylink`) → ASP.NET Core API over HTTP; the API is a client of PostgreSQL and the biller mocks; billers call back into the API via webhooks. | `clients/paylink/src/features/biller-catalog/BillerCatalogAdmin.tsx`, `src/PayLink.Api/Controllers/`, `compose.yaml` |
| **Messaging** | RabbitMQ broker: transactional outbox → `OutboxPublisherProcessor` → `RabbitMqEventPublisher` → durable queues (`paylink.notifications`), retry queue and dead-letter queue → consumer inbox. ADR-003. | `src/PayLink.Infrastructure/Outbox/PostgresOutboxAndInbox.cs`, `src/PayLink.Infrastructure/Messaging/RabbitMqMessaging.cs`, `src/PayLink.Api/Messaging/MessagingWorkers.cs` |
| **Publish-Subscribe** | Topic exchange `paylink.events` with routing keys `payment.completed` / `payment.failed`; the notification queue binds to both; the publisher does not know the subscriber; `PaymentOutcomeEventConsumer` handles and deduplicates. | `src/PayLink.Infrastructure/Messaging/RabbitMqMessaging.cs`, `src/PayLink.Application/Events/PaymentOutcomeEventConsumer.cs` |
| **Web Services** | REST/JSON API documented with OpenAPI; ElectroCo v1/v2 REST, AquaCo SOAP-style XML, and TopUpNet REST adapters and mock services; signed TopUpNet webhook intake and HTTP settlement-file upload. | `src/PayLink.Api/Controllers/`, `src/PayLink.Infrastructure/BillerIntegration/`, `mocks/PayLink.MockBillerHost/` |

### Quality Attributes Summary (Performance, Availability, Modifiability)
- **Performance (payment design):** Wallet locks cover only quote/fraud/hold commit; external HTTP dispatch runs post-commit. `[TEAM INPUT — Mostafa: insert observed 100 payments/sec for 60s load test accepted/completed throughput, p95 latency, and queue backlog]`
- **Availability (payment design):** Live timeouts (10s) and missed callbacks move `SentToBiller -> Unknown` with `P + F` held and persisted `+1, +5, +15` min status checks. Exhaustion or partial/invalid CSV files never release funds. Database loss fails `/health/ready`; broker loss leaves API ready with visible outbox backlog.
- **Modifiability:** Pure Domain/Application core (`0` ASP.NET/EF dependencies), State and Chain of Responsibility patterns, Adapter/Factory for biller protocols, and inbox-guarded worker extraction.

---

## 3. Design Pattern Catalogue Summary

| Pattern | Owner | Problem Solved | Folder Mapping |
|---|---|---|---|
| **State** | Fatma | Prevents illegal transitions, double capture, releasing `Unknown` on timeout, and terminal overwrites (`Completed`, `Rejected`, `Refunded`). | `src/PayLink.Domain/Payments/PaymentState.cs`, `Payment.cs` |
| **Chain of Responsibility** | Fatma | Enforces deterministic pre-hold order: `AccountRestriction -> Velocity (6th = 10m block) -> PrincipalBounds -> DailyExposure (Cairo day)`. Runs *after* idempotency so replays are never counted. | `src/PayLink.Domain/FraudChecks/FraudCheckChain.cs` |
| **Strategy / Adapter / Factory** | Yehia & Mahmoud | `[TEAM INPUT — insert Fee Strategy + Biller Adapter/Factory summaries & folder mappings]` | `PayLink.Domain/Fees/`, `PayLink.Infrastructure/BillerIntegration/` |

*(Include concise Before → AI Prompt → Critique → Final Code excerpts from `docs/design/pattern-catalogue.md`.)*

---

## 4. Test & Coverage Results (NFR-06 & Hard Cases)

### Latest verified CI run: unit and integration suites
- **Result:** [GitHub Actions run 49091560925](https://github.com/birdbox219/PayLink/actions/runs/49091560925) tested PR #13 before merge: **120 Domain/Application + 49 integration tests passed (169 total), zero failures and zero skips**. All six formerly skipped cases ran against freshly migrated PostgreSQL 17.
- **Coverage:** The earlier 45-test slice measured **87.59% Domain** and **79.88% Application** line coverage. These are historical measurements, not the current full-suite figures. CI publishes coverage; the required >70% Domain gate is not yet enforced.
- **Selected TDD Evidence:**
  - `3b33622` (Red: `NotImplementedException` stubs) → `959a334` (Green: `IdempotentPaymentCreator`, `SettlementFileValidator`, `PaymentEvidenceProcessor`, `SettlementFileReconciliationService`) → Domain State/Fraud/Dispatch/Dispute suite (`45` tests green).
  - **HC-01 (Idempotency):** Verified sequential/concurrent replay returns original `202` even post-completion, normalized EGP/phone hashing, and `409` on changed intent.
  - **HC-07 (Settlement Conflict):** Verified authenticated SHA-256 CSV validation, non-release on partial files, and conflicting `Paid` row against `Refunded` payment opening one discrepancy with `0` capture/release calls.

### Full-Stack Integration & Hard Cases Matrix (`HC-01` – `HC-08`)
- The PostgreSQL suite verifies database-backed registration, sessions, KYC, resource authorization, catalog, and callback storage. Payment hard-case evidence in the unit suite does not show these cases running through the payment API, PostgreSQL ledger, and mock billers.
- **Open:** Wire payment creation, the durable hold/capture/release store, and callback-to-settlement handling; then record the HC-01–HC-08 full-stack results. First acceptance slice: pay one ElectroCo bill from request through capture and verify replay does not double-post.

---

## 5. CI/CD Pipeline, ElectroCo v2 & Deployment Comparison

- **CI/CD pipeline:** `build-lint-test` checks formatting, builds Release, applies migrations with the schema-owner account, runs the tests with `paylink_api` for API access, and rejects unexpected skips. `docker-verify` builds and starts a separate Compose stack and checks readiness, system info, and OpenAPI. The CI run did not deploy to the team VM. Coverage enforcement, a deploy/rollback drill, and the load test are still open.
- **ElectroCo v2 evidence (`NFR-04`):** ElectroCo v2 shipped with v1 and the other biller integrations in [PR #9](https://github.com/birdbox219/PayLink/pull/9), commit [`56f9277`](https://github.com/birdbox219/PayLink/commit/56f92779df7e050213d5ef7241655927d3907daf). There was no separate v2 PR. The list below identifies the v2 changes within the larger commit; it is not a standalone PR diffstat.
  - **Production and configuration:** `src/PayLink.Infrastructure/BillerIntegration/ElectroCo/ElectroCoV2Adapter.cs` and the ElectroCo-specific version and signing-secret settings in `src/PayLink.Api/Program.cs`, `compose.yaml`, and `.env.example`. The adapter handles request signing and wire-format conversion behind the unchanged `IBillerAdapter` interface.
  - **Mock biller:** `mocks/PayLink.MockBillerHost/ElectroCoRoutes.cs` and `mocks/PayLink.MockBillerHost/ElectroCoRequestSignature.cs`.
  - **Contract test:** [`ElectroCoV2ContractTests.cs`](https://github.com/birdbox219/PayLink/blob/56f92779df7e050213d5ef7241655927d3907daf/tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs#L15-L53) verifies unsigned requests are rejected, the v2 fields are `billCode` and integer `amountPiasters` (350.00 EGP is 35,000 piasters), fractional piasters are rejected, and v1 and v2 report the same normalized confirmed status. This does not verify HC-08, which requires a newly registered provider to complete a payment through the running stack.
- **Local vs Cloud Deployment Comparison (1 page):** `[TEAM INPUT — Mostafa: insert local Compose vs 2 cloud options cost/scaling/risk table]`

---

## 6. AI Collaboration Lessons & Prompt-Log Analysis

- **Prompt-Log Counts (`docs/Prompt-log.md`):**
  - Total entries recorded to date: **13 entries** (8 Phase 1 entries across Mahmoud, Yehia, Mostafa, Fatma; **5 new Phase 2 entries** by Fatma documenting rejected/fixed AI suggestions; `[TEAM INPUT: add final teammate Phase 2 entries before export]`).
  - Phase 2 rejections/fixes by Fatma: **5** (1. replay returning live status instead of original creation response; 2. missing settlement row auto-refunding `Unknown` on partial files; 3. non-atomic `Failed` / `Refunded` transitions; 4. velocity handler running before active-block check and extending blocks on retry; 5. discrepancy resolution mutating balances/terminal states).
- **Key Lessons Learned:**
  1. AI defaults to optimistic UX patterns (auto-refund on missing CSV rows, returning live status on replay) that violate financial invariants unless constrained by explicit SRS rules and TDD acceptance tests.
  2. Pattern implementations (`State`, `Chain of Responsibility`) enforce clean in-memory rules, but human architecture review is essential to pair them with transaction boundaries, wallet locks, and version checks.
  3. Writing Red tests first exposed subtle edge cases early (e.g., EGP 3-decimal rejection `350.000`, active velocity block non-extension, and Cairo DST boundaries).
