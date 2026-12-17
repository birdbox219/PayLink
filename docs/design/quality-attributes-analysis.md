# PayLink quality attributes: performance, availability, and modifiability

The runtime behaviors below are design targets unless the evidence notes say they were exercised through the running system.

## Performance

Payment authorization (`PaymentAuthorizationService`) acquires the funding-wallet lock only long enough to validate the bound quote, fixed-invoice uniqueness, the Fraud `Chain of Responsibility`, and wallet funds, then commits `FundsHeld`, the hold journal, durable dispatch work, audit, and the `202 Accepted` response together. External biller calls (`PaymentDispatchService.DispatchAsync`) execute **after** commit and outside the wallet lock so slow providers (e.g., AquaCo at 2–4 s or ElectroCo timing out at 10 s) never block other wallet writes. Settlement matching uses indexed `paymentRef` lookups, a unique `(billerCode, fileId)` identity with SHA-256 verification, and in-memory deduplication of identical physical CSV rows before hitting Payment Processing.

**Evidence & gap:** Pure application unit tests verify idempotent replay and post-commit dispatch separation. The SRS NFR-02 target (100 distinct valid payments/sec for 60 s, 6,000 accepted and completed, p95 ≤ 500 ms for local auth/reads) requires the PostgreSQL + Mock Biller + Worker Compose load test (`k6`/NBomber) owned by Quality/DevOps.

## Availability

PayLink prioritizes financial safety over optimistic failure handling. When a live biller times out at 10 s or a TopUpNet callback misses its 15-minute deadline, `PaymentDispatchService` transitions `SentToBiller -> Unknown` and retains `P + F` as Held, scheduling read-only status checks at `+1, +5, +15` minutes from first uncertainty. Exhausting all three checks or receiving a partial/invalid settlement file **never** releases funds (`SettlementFileReconciliationService` skips absence queries unless `manifest.IsComplete && billerAbsenceIsDefinitive`). Only a definitive refusal releases the hold (`Failed -> Refunded` atomically); conflicting settlement evidence against a terminal state opens a discrepancy (`HC-07`) without touching balances. PostgreSQL availability gates `/health/ready` (`503` if down), whereas broker outages only queue outbox backlog without taking down healthy payment APIs.

**Evidence & gap:** Unit tests in `PayLink.Domain.Tests` verify timeout-to-`Unknown` retention, 3-check exhaustion safety, partial-file non-release, HC-07 discrepancy safety, and `ReconciliationWorkerConsumer` inbox deduplication. Live PostgreSQL readiness probes and worker restart/broker-stoppage drills require the full-stack Compose harness.

## Modifiability

The hexagonal modular monolith isolates changing concerns behind explicit ports and GoF patterns:
- **Payment Lifecycle (`State` pattern):** `IPaymentState` and `Payment` encapsulate the nine legal §3.1 edges in `src/PayLink.Domain/Payments/` without scattered conditionals.
- **Risk Rules (`Chain of Responsibility`):** `DefaultFraudCheckChain` separates restriction, velocity, principal bounds, and Cairo daily exposure checks in `src/PayLink.Domain/FraudChecks/`, allowing new rules or overrides without touching controllers.
- **Biller Protocols (`Adapter` + `Factory`):** `IBillerGatewayPort` / `IBillerAdapter` isolates ElectroCo v1/v2, AquaCo XML, and TopUpNet signed callbacks behind protocol adapters (`NFR-04`).
- **Broker Extraction:** `ReconciliationWorkerConsumer` wraps the exact same `SettlementFileReconciliationService -> PaymentEvidenceProcessor` pipeline behind an inbox port, allowing extraction from in-process execution to a RabbitMQ worker with zero changes to Payment Processing rules.

**Evidence & gap:** All Domain and Application modules compile with zero dependencies on ASP.NET, EF Core, or HTTP ([GitHub Actions run 49830597867](https://github.com/birdbox219/PayLink/actions/runs/49830597867): 143 Domain tests passed; the full run also passed 71 PostgreSQL integration tests). An earlier 45-test slice measured 87.59% Domain line coverage; this is not the latest full-suite measurement. The latest CI run emitted a missing `XPlat Code Coverage` collector warning for one project, and it does not enforce the >70% Domain threshold. ElectroCo v1/v2 contract tests cover the adapter boundary, while HC-08 still needs a full payment through a newly registered provider.
