# ADR-003: In-process commands and broker-backed committed events

- **Status:** Accepted by Payment Processing; review requested from Mahmoud Elsayed Musa and Mostafa Mohamed Ahmed
- **Date:** 2026-12-11 (updated 2026-12-12)
- **Author:** Fatma Abdallah Ashour; review requested from Mahmoud Elsayed Musa and Mostafa Mohamed Ahmed
- **Related:** ADR-001 modular monolith; ADR-002 data ownership; `002-module-communication.md` (Biller Integration)

## Context

Payment authorization and settlement require an immediate authoritative decision inside a single transaction, whereas biller dispatch, status polling, receipt notifications, and settlement-file ingestion involve slow I/O or independent retries. Untrusted webhooks and CSV settlement files cannot directly mutate balances or terminal states, and a broker outage must never block healthy local payment commits or cause duplicate financial postings on replay.

## Options

1. **In-process application ports for commands + transactional outbox and broker-backed idempotent consumers for async work (chosen).**
2. **Synchronous HTTP calls between every module and worker from the start.** Couples availability of payments to notifications and reconciliation.
3. **Fire-and-forget broker commands without local transactional outbox.** Risks lost events on crash or duplicate money movement on at-least-once redelivery.

## Decision

1. **Synchronous commands via application ports:** API controllers call `BillInquiryService` and `PaymentAuthorizationService`; Reconciliation calls `PaymentEvidenceProcessor`; Disputes call `IPaymentCompensationPort`. Every financial decision commits state, journal, audit, and outbox rows in one transaction.
2. **Post-commit durable dispatch:** `PaymentDispatchService` claims committed `FundsHeld` work outside the wallet lock, marks `SentToBiller`, sends **principal only (`P`)**, and on timeout/ambiguity transitions to `Unknown` with persisted `+1, +5, +15` minute status checks.
3. **Transactional outbox & idempotent broker consumers:** Committed outcome events (`Completed`, `Refunded`) and `SettlementFileReadyEvent` are published via the outbox to RabbitMQ. `ReconciliationWorkerConsumer` deduplicates `(ConsumerName, EventId)` via `IReconciliationConsumerInbox` before calling `SettlementFileReconciliationService`, ensuring identical behavior in-process and behind the broker.

## Trade-offs

- **Pros:** Clean crash-recovery boundary between local reservation and external I/O; broker downtime pauses async delivery/reconciliation without corrupting financial state or failing API readiness; at-least-once broker delivery stays safe under consumer inbox + payment-version deduplication.
- **Cons:** Adds outbox/inbox tables, lease management, and dead-letter monitoring complexity. Reconciliation runs asynchronously behind the broker, so dashboards must expose run status and backlog clearly.

## Consequences and verification

- `ReconciliationWorkerConsumer` unit tests verify that redelivering `SettlementFileReadyEvent` with the same `EventId` executes reconciliation only once.
- `PaymentDispatchService` unit tests verify that 3 inconclusive status checks leave the payment `Unknown` with funds held (never auto-released).
- Full-stack Compose integration must still prove broker outage survival, worker restart/replay, and HC-05 SMS retry isolation (`Mostafa`).
