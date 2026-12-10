# ADR 002 — Module calls and asynchronous provider evidence

**Status:** Proposed for team review. Provider adapters and mocks implement the HTTP boundary; settlement and broker consumers remain separate integration work.

## Context

PayLink must reserve funds durably before contacting a biller, avoid duplicate charges when the network fails, and keep a biller outage from exhausting capacity for other providers. PostgreSQL is the source of truth for payment decisions and wallet postings. See [SRS §§3–4](../requirements.md#3-financial-and-lifecycle-contract).

## Options

| Option | Benefits | Costs |
|---|---|---|
| Synchronous calls throughout, including payment dispatch and receipts | Fewer moving parts and simple request tracing | A billing or SMS outage extends request latency. Network retries blur whether money moved. Crashes can lose work committed just before a call. |
| In-process application ports for transactional commands, durable dispatch for providers, and broker-backed consumers for committed events | Keeps related database writes atomic, hides wire formats, and lets slow providers and delivery channels fail independently | Requires durable work records, idempotent consumers, replay handling, and observability of queue age and failures. |
| Broker for all module communication, including wallet mutations | Strong separation of deployable components | Splits financial decisions across messages, creating coordination and recovery costs for operations that require one PostgreSQL transaction. |

## Decision

Use in-process application ports for catalog queries and financial commands. Commit the payment and hold with their audit and durable dispatch work before sending principal to any provider. Use one adapter per protocol behind `IBillerAdapter`. Dispatch and status checks use a stable provider reference and independent provider capacity. A callback or imported settlement file supplies evidence; Payment Processing alone decides settlement and invokes the ledger posting operation.

Use committed outbox events to drive Notifications and Reconciliation. Establish the in-process flow first, then move those consumers behind the broker. Acknowledge only after durable handling; deduplicate repeated events and expose retry/backlog state. Broker outages delay delivery work, while a provider timeout leaves the payment held pending definitive evidence. A technical retry must never create a new logical pay request.

## Verification

Contract tests exercise each provider's native HTTP format. The full stack must separately prove **HC-02**, **HC-03**, and **HC-06** against real PostgreSQL with faults enabled, and demonstrate that a healthy provider still completes when another times out. **HC-08** checks that new providers or versions do not require changes to existing financial modules.
