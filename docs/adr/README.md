# Architecture decision records

This directory records the three coordinated Phase 2 decisions owned and coordinated across Payment Processing, Ledger, Biller Integration, and Delivery. They share one core invariant: **Payment Processing is the sole authority allowed to advance payment state, settle a payment, or trigger a financial posting.**

| ADR | Decision | Related decisions |
|---|---|---|
| [ADR-001](001-modular-monolith.md) | Start as a hexagonal modular monolith; extract selected workers later. | ADR-002 and ADR-003 define ownership and communication within that topology. |
| [ADR-002](002-data-ownership.md) | Give each module authoritative ownership of its data and writes, using one PostgreSQL transaction where financial atomicity requires it. | ADR-001 chooses deployment boundaries; ADR-003 defines cross-module requests and events. |
| [ADR-003](003-communication-and-extraction.md) | Use in-process application ports first and a transactional outbox/broker for extracted workers. | ADR-001 chooses extraction order; ADR-002 keeps data decisions with their owning module. |

> **Note on teammate branch alignment:** On `upstream/main`, Biller Integration authored a complementary communication note (`002-module-communication.md`) focused on `IBillerAdapter` HTTP isolation and outbox delivery; its decisions align with [ADR-003](003-communication-and-extraction.md) below.

These records document the architecture decisions and implemented Domain/Application boundaries (`PayLink.Domain` + `PayLink.Application` + `PayLink.Domain.Tests`). PostgreSQL persistence, broker runtime, and full-stack Compose verification are tracked in the team integration and DevOps deliverables.
