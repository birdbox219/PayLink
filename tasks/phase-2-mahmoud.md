# PayLink Phase 2 — Mahmoud's implementation plan

**Owns:** Biller Catalog and its admin screen, provider adapters and mock billers, ElectroCo v2, integration evidence, and demo production/submission. See the [team assignments](phase-2.md), [SRS §§4–9](../docs/requirements.md#4-integration-contracts), [solution guide](../docs/project-structure-and-solution.md), and [design index](../docs/design/README.md).

**Original baseline:** `PayLink.slnx` contained the API, Domain, and Domain tests. Compose ran the API and PostgreSQL 17. Application, Infrastructure, mocks, and the React client had no implementation. The plan is ordered by dependency.

**Implementation evidence:** The catalog API, catalog admin component, three provider mocks and adapters, callback inbox, and ElectroCo v2 are implemented. Both migrations applied to a disposable PostgreSQL 17.9 instance, and the solution passed 19 tests with no skips. [Integration notes](../docs/biller-integration.md) list the configuration and v2 files. Those are historical biller-slice results. Payment Processing now uses the provider port, and CI verifies an ElectroCo v1 payment through the API and PostgreSQL. The authenticated admin-shell integration and the provider-specific hard cases below remain open.

**Verified baseline (2026-12-17, `64f93c6`):** [PayLink CI on `main`](https://github.com/birdbox219/PayLink/actions/runs/50064754371) passed 149 domain and 86 integration tests (235 total, zero skipped); Docker verification passed and Domain line coverage was 89.81%. This is CI evidence, not work deployed on the team VM or proof that all eight hard cases pass.

**Your remaining sequence:** Pair with Yehia on the catalog admin screen and disable behavior; collect HC-02/03/06/08 evidence with Fatma and Mostafa; finish the Adapter/Factory and ADR evidence for Fatma’s PDF; then record, edit, and submit the demo with the PDF after verifying the release tag.

**Deployment evidence:** [The VM smoke check](../docs/remote-development.md#phase-2-biller-deployment) passed for `56f9277`. The checked items below are verified within the biller scope; open items cover team integration and course evidence.

## 1. Establish contracts and a runnable test baseline

- [x] Install .NET SDK 10.0.405 into the gitignored project-local `.dotnet/` folder. Verify Release build and tests with PostgreSQL and smoke-test the Docker deployment on the VM.
- [x] Run PostgreSQL-backed integration tests in CI using the disposable migrated database. The verified baseline above passed all 86 integration tests with zero skips. This does not close the full-stack cases below.
- [x] Integrate with **Fatma** through the implemented Application-layer provider port for inquiry, principal-only pay, and status by stable reference. Return normalized invoice identity, amount/currency, provider reference, and outcomes such as confirmed success, definitive refusal, accepted/pending, or uncertain. A signed callback retry test covers recovery from an existing inbox record with a stubbed gateway. Fatma owns quote issuance, authorization, dispatch/retry policy, and settlement; the adapter does not post ledger entries or advance payment state.
- [ ] Coordinate the Application/Infrastructure project scaffolding, EF migration chain, and admin authorization/audit contracts with **Yehia**. Agree on the admin screen's app shell and auth integration. Coordinate Compose, test-project wiring, and the disposable PostgreSQL fixture with **Mostafa**.
- [ ] Record each feature's TDD cycle as **red → green → refactor**: run the focused test and verify it fails for the intended behavior, implement the smallest working slice, then clean up and rerun. Keep the commits for review; coordinate with the team before squash-merging evidence. Use deterministic time and fault controls; exercise real provider HTTP contracts and real PostgreSQL constraints in integration tests. Don't count a failure caused by missing tooling or services as a red test.

## 2. Deliver ElectroCo v1 as the first provider slice

- [x] Verify ElectroCo inquiry, exact principal, stable-reference replay and conflict handling, read-only status, and the distinction between definite refusal and an uncertain response.
- [x] Build the ElectroCo mock, REST adapter, provider factory, delay controls, and Compose service wiring.
- [ ] **Refactor/verify:** Keep wire DTOs and HTTP options inside the integration, inject clock/configuration where needed, and ensure ambiguous pay requests are never retried automatically by the HTTP layer. With Fatma, verify **HC-02**: a 12-second response leads to `Unknown` at 10 seconds, leaves the full hold intact, and later captures once without a second pay call.

## 3. Build the PostgreSQL-backed Biller Catalog and admin screen

- [ ] **Red:** Test active-only discovery; typed required-field definitions and valid service amount bounds; rejection of an unregistered adapter and duplicate codes; Admin-only writes; stale updates returning `412`; and audit writes rolling back with failed changes. In a cross-module test, disable a service and verify new quotes/authorizations reject while an already-held payment still settles.
- [x] Add biller/service models, migrations, synthetic seed rows, authenticated catalog reads, and versioned admin operations. Verify authorization, stale writes, disabled visibility, and the audit write against PostgreSQL.
- [x] Build and type-check the React admin component. Confirm that the catalog and webhook paths appear in the deployed API's OpenAPI document.
- [ ] **Refactor/verify:** Keep protocol parsing out of the catalog. Build the React + TypeScript admin screen in `clients/paylink/` with Yehia's shell: list, create, edit and disable billers/services; edit required fields and bounds; handle validation, loading, permission and stale-version errors. Test with the real API, including refresh after conflict. Verify fresh and populated database migrations.

## 4. Add AquaCo and TopUpNet, then verify provider isolation

- [x] Build AquaCo and TopUpNet mock modes and adapters. Verify XML refusal mapping, TopUpNet acceptance and signatures, and duplicate/conflicting webhook evidence storage. Add settlement fixtures and verify all three mock health endpoints on the VM.
- [ ] **AquaCo red → green → refactor:** Test XML inquiry/pay/status, nominal delay controls, overpayment/business refusal mapping, and ambiguous handling of malformed XML or transport failure. Add the adapter and mock mode. The controlled CI refusal case uses a gateway stub and no RabbitMQ. With Fatma and Mostafa, prove **HC-03** on the configured AquaCo path: a definitive refusal records `Failed → Refunded`, releases the full hold once, leaves no earned fee/commission, and sends an SMS with a safe reason.
- [ ] **TopUpNet red → green → refactor:** Test initial acceptance without capture, delayed success/failure callback delivery, invalid/stale signatures, reference/amount/currency mismatch, duplicate event IDs, and conflicting outcomes. Add the adapter, mock mode, and `POST /api/webhooks/{billerCode}`. Verify the signed timestamp and raw body, correlate evidence, quarantine mismatches, and acknowledge only after durable handling. The signed replay test proves one capture with a pending stub, not delivery by the configured mock. With Fatma and Mostafa, prove **HC-06** on the running stack: duplicate valid callbacks are acknowledged with one capture, one agent commission, and one logical SMS/push pair.
- [ ] **Cross-provider tests:** Run the same mock image in three independently configured Compose services. Each serves only its own endpoints, health, failure controls, and reference history. Exercise slow/down ElectroCo while healthy peers still complete, with separate provider capacity and deadlines. Give Fatma settlement CSV/manifest fixtures for paid, refused, and contradictory evidence.

## 5. Prove extensibility and apply ElectroCo v2

- [x] Pass ElectroCo v1/v2 contract tests and verify adapter registration with a small extra test provider. Document the v2 files and protocol.
- [ ] **HC-08:** Add a small extra test provider through the adapter registration and configuration. Run existing payment tests unchanged and retain the changed-file list. NetCo is a separate optional item; if included, own the CSV exchange and its replay contract, with Fatma deciding settlement.
- [x] Document the actual v2 history: [PR #9](https://github.com/birdbox219/PayLink/pull/9) delivered both versions in `56f9277`; there was no separate v2 PR. If the course requires different evidence, confirm that with the course staff rather than inventing a PR.
- [x] Verify version selection, signing and exact piaster conversion at the ElectroCo adapter boundary.
- [ ] Attach the changed-file list and separate adapter/configuration changes from mock/test changes. Record an HC-08 payment on the configured new provider path; contract tests and the green ElectroCo v1 runtime test do not close this item.

## 6. Deliver documentation, demo, and submission

- [x] Draft the module-communication ADR, add v2 report material and mock scenario controls, and document the handoffs for Yehia, Fatma, and Mostafa.
- [ ] Write the module-communication ADR with at least two alternatives, trade-offs, failure/recovery behavior and the chosen contract. Document **Adapter** and **Factory** with before code, AI refactoring prompt and answer, critique, final code, and repository paths. Record genuine AI suggestions you fixed or rejected in the team [prompt log](../docs/Prompt-log.md).
- [ ] Send Fatma the ElectroCo v2 changed-file list, case results, pattern write-ups, and the ADR for the final PDF. Link test results to **HC-02, HC-03, HC-06, HC-08**, noting which were adapter-only and which were verified with the running stack.
- [ ] Prepare synthetic demo records and controllable success/refusal scenarios. **Shoot, edit, and export the eight-minute video:** record a successful mock bill payment, a refused payment with the wallet hold returned, and Mostafa showing the pipeline deploying. Verify the final export is playable and contains all three scenes.
- [ ] Collect Fatma's PDF, confirm with Mostafa that the `final` tag identifies the tested Phase 2 release, and submit the PDF and demo as required by the course.

**Done:** Catalog and provider work runs in the normal app and Compose entry points, the catalog admin screen uses the real API, required tests pass with recorded TDD evidence, and the v2 diff, ADR, pattern notes, PDF contribution, and video are ready for the verified release.
