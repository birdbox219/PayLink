# PayLink — Phase 2 work assignments

**TEAM WORK MAKES DREAM WORK**

Each feature owner delivers implementation, tests, migrations for their tables, and OpenAPI documentation for their endpoints. Should and Could items follow the SRS priorities; document any agreed deferral with its owner and impact. Work required by a hard case stays in scope.

**Verified baseline (`2026-12-18`, `main` `7a16ca2`, PR #105 + PR #106):** [CI run `50285657749`](https://github.com/birdbox219/PayLink/actions/runs/50285657749) passed **154 domain and 109 integration tests (263 total, zero skipped)**, **82.67% Domain line coverage** (`>70%` gate enforced), **19 frontend Vitest tests**, **185 API contract entries**, **Chromium Playwright + axe-core E2E**, dependency/secret/privacy scans (`security-scan.py`, `check-privacy.sh`), operational rehearsals (`upgrade.sh`, `rotate-secrets.sh`, `crash-window.sh`, `faults.sh`), and OpenTelemetry k6 benchmarks (`6,000/6,000` sustained `p95=97.80 ms`, `5,299/5,299` stress `p95=80.52 ms` in [performance.md](../docs/release/evidence/performance.md)). Live stack verified on `birdbox` (`paylink-smoke`) with [scripts/seed-demo.py](../scripts/seed-demo.py).

**Remaining before final course submission:** Record and export the 8-minute demo video, verify the `final` Git tag points to the merged `main` commit, complete human UAT in [results.csv](../docs/release/results.csv) if required, and prepare for individual lab discussions.

---

## Yehia Ashraf — Accounts, Wallet, Pricing, Frontend

- [x] Build registration, login, refresh/logout, role and ownership checks, agent provisioning, and verification tiers, including KYC upgrade and password recovery (`CustomerRegistrationApiTests`, `AuthSessionApiTests`, `PasswordResetApiTests`, `KycUpgradeApiTests`, `AgentProvisioningApiTests`, `ResourceAuthorizationApiTests`).
- [x] Implement Available/Held balances, ledger history, simulated card funding, agent float, and agent cash-in ([WalletTopUpApiTests](../tests/PayLink.Integration.Tests/WalletTopUpApiTests.cs), [AgentFloatAndCashInApiTests](../tests/PayLink.Integration.Tests/AgentFloatAndCashInApiTests.cs)).
- [x] Build balanced, append-only journals, expose hold/capture/release/compensation to Payment Processing, link postings to audit logs, and enforce ledger integrity ([LedgerJournalIntegrationTests](../tests/PayLink.Integration.Tests/LedgerJournalIntegrationTests.cs), [RefundAndIntegrityTests](../tests/PayLink.Integration.Tests/RefundAndIntegrityTests.cs)).
- [x] Implement configurable fixed, percentage, tiered, and promotional fees, plus agent commission and exact EGP rounding ([FeePolicyTests](../tests/PayLink.Domain.Tests/FeePolicyTests.cs), [PricingTests](../tests/PayLink.Integration.Tests/PricingTests.cs)).
- [x] Build `clients/paylink/` React + TypeScript app shell, sign-in/recovery, wallet/ledger, catalog, inquiry/quote/pay, receipts, agent cash-in/walk-in, catalog admin, and support screens, verified via Vitest (`19/19`) and Chromium Playwright journeys ([journeys.py](../tests/e2e/journeys.py)).
- [x] Verify **HC-04** (concurrent payments racing for the same wallet never produce a negative balance: `PaymentAuthorizationAndHc01Tests` + `LedgerJournalIntegrationTests`).
- [x] Supply **Strategy** fee-policy before/after excerpt, AI critique, and folder mapping in [pattern-catalogue.md](../docs/design/pattern-catalogue.md) and [final-report.md](../docs/report/final-report.md).

## Mahmoud Elsayed — Biller Catalog, Mock Providers, ElectroCo v2, and Demo Video

See [Mahmoud's implementation checklist](phase-2-mahmoud.md), the [biller integration guide](../docs/biller-integration.md), and the [VM runbook](../docs/remote-development.md).

- [x] Implement and verify PostgreSQL-backed catalog reads, versioned admin create/edit/disable operations (`412` stale version protection), and the React admin UI integrated into the authenticated shell ([BillerCatalogApiTests](../tests/PayLink.Integration.Tests/BillerCatalogApiTests.cs)).
- [x] Implement ElectroCo REST (`v1`/`v2`), AquaCo SOAP XML, and TopUpNet async mocks and adapters with delay/refusal controls, signed callbacks, webhook inbox, and settlement fixtures.
- [x] Verify ElectroCo `v1`/`v2` contract, provider factory registration, module-communication ADR ([ADR-002/003](../docs/adr/README.md)), and **HC-02 / HC-03 / HC-06 / HC-08** across domain, integration, and browser/Compose runs ([traceability.md](../docs/release/traceability.md)).
- [x] Support optional **NetCo** daily batch settlement CSV export, signed manifest import, and discrepancy workflow ([BackendCompletionTests](../tests/PayLink.Integration.Tests/BackendCompletionTests.cs)).
- [x] Finish **Adapter** and **Factory** before/after code + AI critique write-ups in [pattern-catalogue.md](../docs/design/pattern-catalogue.md) and [final-report.md](../docs/report/final-report.md).
- [ ] **Shoot, edit, and export the 8-minute demo video** (successful bill payment, failed payment hold release, and CI pipeline deploying).

## Fatma Abdallah — Payment Processing, Fraud, Reconciliation, and Architecture

- [x] Build inquiry, expiring quotes, explicit price consent, customer and agent payments, original-response idempotency, fixed-invoice duplicate protection, and payment history (`PaymentRuntimeIntegrationTests`).
- [x] Implement and verify the `IPaymentState` State machine, `FraudCheckChain`, unattended dispatch/status checks (`+1/+5/+15` min), and PostgreSQL hold/capture/release/compensation (`PaymentStateMachineTests`, `FraudCheckChainTests`, `PaymentDispatchTimelineAndDisputeTests`, `RefundAndIntegrityTests`).
- [x] Build support payment timeline, discrepancy resolution, KYC/block moderation, completed dispute review, and finance reporting endpoints + UI ([acceptance.md](../docs/release/acceptance.md), [journeys.py](../tests/e2e/journeys.py)).
- [x] Implement signed settlement ingestion, discrepancy detection, broker-backed reconciliation intake, and **HC-01 / HC-02 / HC-07** crash/restart recovery (`Ac11CrashAfterProviderCommitRecoversViaStatusCheckWithSingleCapture`, `crash-window.sh`).
- [x] Document **State** & **Chain of Responsibility** in [pattern-catalogue.md](../docs/design/pattern-catalogue.md), coordinate [ADRs 001–003](../docs/adr/README.md), author [quality-attributes-analysis.md](../docs/design/quality-attributes-analysis.md), and keep [Prompt-log.md](../docs/Prompt-log.md) updated with 5 Phase 2 rejections/fixes.
- [x] Assemble all 5 design patterns and deployment comparison inputs and export the **final PDF (4 pages)** ([PayLink-Phase2-Final-Report.pdf](../docs/report/PayLink-Phase2-Final-Report.pdf) from [final-report.md](../docs/report/final-report.md)); present the failed/refunded payment scene in Mahmoud's demo video (`[ ]` recording pending).

## Mostafa Mohamed — Notifications, Quality, DevOps

- [x] Implement mock SMS/push receipts, retry-to-undelivered (**HC-05**), notification destination preferences, transactional outbox publisher, and RabbitMQ broker consumers (`NotificationsIntegrationTests`, `RabbitMqMessagingIntegrationTests`).
- [x] Build Dockerfiles, full-stack [compose.yaml](../compose.yaml), HTTPS [compose.staging.yaml](../compose.staging.yaml), and OpenTelemetry/Prometheus/Grafana/Loki/Alertmanager [compose.observability.yaml](../compose.observability.yaml).
- [x] Enforce formatting, Release build, zero-skip PostgreSQL integration tests, `>70%` Domain coverage (`82.67%`), security/privacy scans, and ops drills (`upgrade.sh`, `rotate-secrets.sh`, `crash-window.sh`, `faults.sh`) in [CI](../.github/workflows/ci-cd.yml).
- [x] Verify **100+ payments/sec sustained (`6,000/6,000` in 60s, `p95=97.80 ms`)**, stress (`5,299/5,299`), 30-min soak (`1,800/1,800`), provider isolation, restore drills, SSH VM deployment ([deploy.ps1](../scripts/deploy.ps1) / [deploy.sh](../scripts/deploy.sh)), rollback procedure ([readiness.md](../docs/release/readiness.md)), and the 2-command + self-service [README](../README.md).
- [x] Add the **local-vs-cloud deployment comparison** to [final-report.md](../docs/report/final-report.md); present CI/CD deployment in Mahmoud's demo video (`[ ]` recording pending).

## Shared submission & human gates

- [ ] Finish recording and submit the **8-minute demo video** alongside the exported [PayLink-Phase2-Final-Report.pdf](../docs/report/PayLink-Phase2-Final-Report.pdf).
- [ ] After this final docs/PDF commit merges to `main`, verify and move the `final` Git tag to the merged `main` commit (keep UAT [results.csv](../docs/release/results.csv) honestly `Pending` unless human sessions are executed).
- [ ] Each team member reviews the commit history and prepares for the individual lab discussion (20-minute live change + test, 10-minute Q&A).
