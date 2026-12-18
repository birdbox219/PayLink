# Working on PayLink

**Current checkout:** `PayLink.slnx` contains `PayLink.Domain`, `PayLink.Application`, `PayLink.Infrastructure` (EF Core PostgreSQL 17 migrations), `PayLink.Api`, `PayLink.MockBillerHost` (ElectroCo v1/v2, AquaCo XML, TopUpNet async), `PayLink.Domain.Tests`, and `PayLink.Integration.Tests`. The repository also includes the React/TypeScript client (`clients/paylink/` + Vitest), Playwright E2E/contract suites (`tests/e2e/`), k6 load suite (`tests/load/`), operational/security/upgrade drills (`tests/operations/`), and an OpenTelemetry/Prometheus/Grafana/Loki overlay (`compose.observability.yaml`). [CI](.github/workflows/ci-cd.yml) enforces formatting, Release build, zero-skip domain + Postgres integration tests (>70% domain coverage gate), frontend build/tests, secret/dependency scans, Docker/Playwright/contract verification, and operational rehearsals (`upgrade.sh`, `rotate-secrets.sh`, `crash-window.sh`, `faults.sh`).

## Working here

- Compose may run on a contributor's workstation or a separate host. Do not assume a host OS, hypervisor, SSH alias or shared path; the PostgreSQL initialization file must be present on the Docker host.
- Use `python3 scripts/seed-demo.py` to seed the 6 synthetic `@example.org` local/dev mock accounts for manual testing; never commit real credentials, `.env`, `.env.*` (except `.example`), or `.paylink.env`.
- Keep Git local unless explicitly asked to configure a remote or push; never tag or publish a GitHub release without explicit authorization, and keep human UAT records in [results.csv](docs/release/results.csv) honestly `Pending` until executed by real participants.
- The [SRS](docs/requirements.md) owns business rules. Preserve `US-*` and `HC-*` IDs when revising them; update the corresponding `.puml` sources using the [diagram-to-requirement index](docs/design/README.md). Check changed links and render changed diagrams with PlantUML.

## Payment rules easy to get wrong (SRS §§2–3)

- Claim `(actor, operation, key)` before counting velocity or consuming a quote. Replay the **original creation response**, not the current status; changed intent returns `409`. A different key still cannot pay an active or paid fixed invoice twice.
- Derive Available and Held from balanced, append-only journals. Reject over-precise EGP inputs; round calculated fees once. Reserve **principal + fee** from the funding wallet (agent float for retail); send only **principal** to the biller after commit, outside the wallet lock.
- A timeout leaves funds Held in `Unknown`. Exhausted retries or a missing settlement file do not justify release. A proven refusal releases the hold; an approved dispute after `Completed` posts compensation without changing that terminal state.
- Commit financial effects, transitions, audit and outbox together. Only Payment Processing settles a payment; duplicate callbacks, reconciliation evidence and receipt retries must not post money twice.
