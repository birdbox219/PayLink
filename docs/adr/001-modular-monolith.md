# ADR-001: Modular monolith first

- **Status:** Accepted by Payment Processing; coordinated for team review
- **Date:** 2026-12-11 (updated 2026-12-12)
- **Author:** Fatma Abdallah Ashour; architecture review requested from Mahmoud Elsayed Musa
- **Related:** ADR-002 data ownership; ADR-003 communication and extraction

## Context

PayLink must commit a payment state transition, balanced ledger journal, quote consumption, audit evidence, and outbox event as a single atomic decision, while keeping biller I/O and slow notification/reconciliation work decoupled from wallet locks. The team is building a course-scale system with four production layers (`Domain`, `Application`, `Infrastructure`, `Api`), mock billers, and a local Compose deployment. Splitting financial modules into separate network microservices from day one would turn a single ACID payment decision into distributed sagas and complicate local debugging and testing.

## Options

1. **Hexagonal modular monolith (chosen):** One deployable API with strict layer/module boundaries and application ports (`PayLink.Domain` -> `PayLink.Application` -> `PayLink.Infrastructure`/`Api`), sharing one PostgreSQL transaction for local financial decisions and extracting asynchronous consumers (Notifications, Reconciliation) behind a broker in Phase 2.
2. **Microservices from the start:** Independently deployed Payment, Wallet, Fraud, Reconciliation, and Notification services communicating over HTTP/broker from day one.
3. **Unstructured layered monolith:** One deployable where any controller or service can read and mutate any table directly without module ports.

## Decision

Start with a hexagonal modular monolith and keep module slices explicit inside the layered solution:
- `PayLink.Domain` owns `Payment` (State pattern), `Quote`, `FraudCheckChain` (Chain of Responsibility), `PercentageFee`, and `EgpMoney`/`CairoBusinessDate`.
- `PayLink.Application` owns `IdempotentPaymentCreator`, `BillInquiryService`, `PaymentAuthorizationService`, `PaymentDispatchService`, `PaymentTimelineAndDisputeService`, `SettlementFileValidator`, `PaymentEvidenceProcessor`, `SettlementFileReconciliationService`, `DiscrepancyResolutionService`, and `ReconciliationWorkerConsumer`, communicating with Infrastructure via ports.
- Extract Notifications and Reconciliation as broker-backed workers only after the identical in-process behavior passes the acceptance cases (`HC-01`, `HC-05`, `HC-07`).

## Trade-offs

- **Pros:** Atomic PostgreSQL transactions for authorization and settlement; simple local stepping/testing without distributed tracing across five APIs; clear extraction seams (`ReconciliationWorkerConsumer` calls the exact same `SettlementFileReconciliationService` -> `PaymentEvidenceProcessor` port as the in-process monolith).
- **Cons:** Module boundaries depend on project-reference discipline (`Domain` has zero dependencies; `Application` has zero EF/HTTP dependencies) and PR review rather than network isolation. A single API deployable shares process lifecycle until workers are extracted, and PostgreSQL availability gates readiness.

## Consequences and verification

- All external biller calls (`InquireAsync`, `PayAsync`, `GetStatusAsync`) execute outside wallet locks after the `FundsHeld` commit.
- `PayLink.Domain.Tests` verifies the Domain State machine, Fraud Chain, HC-01 replay/intent conflict, dispatch timeouts (`+1/+5/+15` min), HC-07 discrepancies, disputes, and `ReconciliationWorkerConsumer` deduplication in-process.
- Full-stack Compose verification and worker restart/replay tests validate the extracted worker runtime once Infrastructure and broker hosts are wired.
