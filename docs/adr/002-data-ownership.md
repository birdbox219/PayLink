# ADR-002: Module-owned data and financial writes

- **Status:** Accepted by Payment Processing; ledger review requested from Yehia Ashraf Esmat
- **Date:** 2026-12-11 (updated 2026-12-12)
- **Author:** Fatma Abdallah Ashour; data/ledger review requested from Yehia Ashraf Esmat
- **Related:** ADR-001 modular monolith; ADR-003 communication and extraction

## Context

Payment processing, wallets, biller adapters, notifications, and reconciliation all interact with payment lifecycle data. Letting multiple modules directly update payment status or wallet balances would allow duplicate settlement, replay bugs, negative balances, or silent overwrites of terminal states (`Completed`, `Rejected`, `Refunded`). Conversely, giving every module its own physical database initially would prevent atomic hold/capture/release commits.

## Options

1. **Module-owned records in one PostgreSQL database (chosen):** Each module owns its tables/entities, invariants, and write ports; selected authorization and settlement commands execute inside one local PostgreSQL transaction coordinated through explicit application ports.
2. **Shared tables with unrestricted cross-module writes:** Any service or worker can `UPDATE Payments` or `UPDATE Wallets` directly.
3. **Database per module from day one:** Separate PostgreSQL instances per module coordinated exclusively by eventual-consistency sagas.

## Decision

Assign authoritative write ownership by business capability within one PostgreSQL 17 database:
- **Payment Processing** owns `Quotes`, `Payments`, `PaymentStateTransitions`, `PaymentRetrySchedules`, `IdempotencyRecords`, and `DisputeCases`. Only Payment Processing may transition `Payment` state or request a hold, capture, release, or compensation.
- **Accounts & Wallet** (Yehia) owns `Users`, `Wallets`, `Restrictions`, `Journals`, `LedgerEntries`, and `AgentReceivables`. Balances (`Available`, `Held`) are derived from balanced append-only journals—never mutable columns.
- **Biller Integration** (Mahmoud) owns `Billers`, `Services`, `CallbackInbox`, and `CallbackConflicts`.
- **Reconciliation** (Fatma) owns `ReconciliationRuns`, validated file digests/rows, and `ReconciliationDiscrepancies`. Reconciliation **never** edits payment rows or posts ledger lines directly; it submits normalized `SettlementEvidence` through `PaymentEvidenceProcessor`.
- **Notifications & Audit/Outbox** (Mostafa) own `NotificationDeliveries`, `ConsumerInbox`, `AuditLogs`, and `OutboxMessages`.

## Trade-offs

- **Pros:** One PostgreSQL transaction commits payment state, balanced journal, audit record, and outbox event atomically (`IPaymentAuthorizationUnitOfWork`, `IPaymentSettlementStore`). Unique constraints enforce `(actor, operation, key)` idempotency, fixed-invoice uniqueness across wallets, and file-identity conflict quarantine.
- **Cons:** Shared database failure affects all modules; database roles (`paylink_api` without DDL or `UPDATE/DELETE` on posted ledger lines) and code review must prevent bypassing module ports. Moving any module to a separate store later would require explicit saga compensation.

## Consequences and verification

- `IdempotentPaymentCreator` scopes keys strictly to `(actorId, operation, key)` with canonical intent hashing (`CanonicalPaymentIntent`).
- `PaymentEvidenceProcessor` validates biller, principal, currency, and external reference; duplicate terminal evidence is recorded as a no-op, while conflicting evidence (e.g., `Paid` file row for a `Refunded` payment in **HC-07**) opens one `SettlementDiscrepancy` by `ConflictKey` with zero capture/release calls.
- `DiscrepancyResolutionService` records human disposition and mandatory reason without mutating balances or terminal payment states; post-completion disputes use `IPaymentCompensationPort` while keeping `Payment.StateKind == Completed`.
