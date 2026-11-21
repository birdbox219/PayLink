# Working on PayLink

**Current checkout:** `PayLink.slnx` contains the API, domain library and xUnit domain tests. [CI](.github/workflows/ci-cd.yml) builds/tests the solution and smoke-tests Compose on hosted Linux. Migrations, mock billers and integration test projects in the [solution guide](docs/project-structure-and-solution.md) remain planned.

## Working here

- Compose may run on a contributor's workstation or a separate host. Do not assume a host OS, hypervisor, SSH alias or shared path; the PostgreSQL initialization file must be present on the Docker host.
- Keep Git local unless explicitly asked to configure a remote or push; the GitHub release plan is not authorization to publish.
- The [SRS](docs/requirements.md) owns business rules. Preserve `US-*` and `HC-*` IDs when revising them; update the corresponding `.puml` sources using the [diagram-to-requirement index](docs/design/README.md). Check changed links and render changed diagrams with PlantUML.

## Payment rules easy to get wrong (SRS §§2–3)

- Claim `(actor, operation, key)` before counting velocity or consuming a quote. Replay the **original creation response**, not the current status; changed intent returns `409`. A different key still cannot pay an active or paid fixed invoice twice.
- Derive Available and Held from balanced, append-only journals. Reject over-precise EGP inputs; round calculated fees once. Reserve **principal + fee** from the funding wallet (agent float for retail); send only **principal** to the biller after commit, outside the wallet lock.
- A timeout leaves funds Held in `Unknown`. Exhausted retries or a missing settlement file do not justify release. A proven refusal releases the hold; an approved dispute after `Completed` posts compensation without changing that terminal state.
- Commit financial effects, transitions, audit and outbox together. Only Payment Processing settles a payment; duplicate callbacks, reconciliation evidence and receipt retries must not post money twice.
