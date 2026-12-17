# PayLink — Phase 2 work assignments


 **TEAM WORK MAKES DREAM WORK**

 
Each feature owner delivers implementation, tests, migrations for their tables, and OpenAPI documentation for their endpoints. Should and Could items follow the SRS priorities; document any agreed deferral with its owner and impact. Work required by a hard case stays in scope.

**Verified baseline (2026-12-17, `64f93c6`):** [PayLink CI on `main`](https://github.com/birdbox219/PayLink/actions/runs/50064754371) passed 149 domain and 86 integration tests (235 total, zero skipped); Docker verification passed and Domain line coverage was 89.81%. This is CI evidence, not work deployed on the team VM or proof that all eight hard cases pass.

**Before submission:** Finish the authenticated client and catalog/admin integration, capture the outstanding running-stack hard cases and load/restart evidence, verify the VM commit and `final` tag, and finish the PDF and eight-minute demo. Optional features and course write-ups retain their existing owners.

## Yehia Ashraf — Accounts, Wallet, Pricing, Frontend

- [ ] Build registration, login, refresh/logout, role and ownership checks, agent provisioning, and verification tiers. Own the KYC upgrade and password recovery stories.
- [x] Implement Available/Held balances, ledger history, simulated card funding, agent float, and agent cash-in. API evidence: [wallet funding tests](../tests/PayLink.Integration.Tests/WalletTopUpApiTests.cs) and [PostgreSQL agent tests](../tests/PayLink.Integration.Tests/AgentFloatAndCashInApiTests.cs). Client verification remains below.
- [ ] Build balanced, append-only journals and expose hold, capture, and release to Payment Processing. Link postings to audit records and implement the ledger-integrity check. Own the wallet side of completed-payment compensation if that feature ships.
- [ ] Implement configurable fixed, percentage, tiered, and promotional fees, plus agent commission and exact EGP arithmetic. Own fee configuration and its optional admin editor.
- [ ] Own `clients/paylink/`: build the React + TypeScript app shell, sign-in, wallet funding/history, catalog, inquiry, quote review, confirmation, payment status and receipts, agent cash-in, and agent bill-sale screens. Integrate Mahmoud's catalog admin screen and Fatma's support screens. Test the full flow with the real API, including the paginated ledger and current `availableBalance`/`heldBalance` contract. Existing card top-up retries can replay older stored JSON; check both shapes if the demo database retains pre-#22 responses.

- [ ] Own **HC-04** (two payments race for the same wallet). Preserve the **wallet reservation** TDD commit sequence and document the **Strategy** pattern.


## Mahmoud Elsayed — Biller Catalog, Mock Providers, ElectroCo v2, and Demo Video

See [Mahmoud's implementation checklist](phase-2-mahmoud.md), the [team handoff](../docs/biller-integration.md#team-handoff), and the [VM verification record](../docs/remote-development.md#phase-2-biller-deployment).

- [x] Implement and verify the PostgreSQL-backed catalog reads, versioned admin create/edit/disable operations, input-definition validation, and the React admin component. The API filters disabled catalog entries.
- [ ] Mount the admin component in Yehia's authenticated shell and verify with Fatma that disabling a service blocks new quotes/authorizations while in-flight payments still settle.
- [x] Implement the ElectroCo REST, AquaCo SOAP-style XML, and TopUpNet async mocks and adapters, with delay/refusal controls, signed callbacks, durable webhook intake, and settlement fixtures. All three mock health endpoints responded on the VM.
- [x] Verify ElectroCo v1 and v2 provider contracts: renamed fields, exact integer piasters, signed requests, and unchanged normalized outcomes. Verify that an extra test provider can register through the existing adapter factory.
- [ ] Finish the course change-request evidence using [PR #9](https://github.com/birdbox219/PayLink/pull/9), the [v2 change scope](../docs/biller-integration.md#electroco-v2-report-material), and a running Payment Processing test. There was no standalone v2 PR; the adapter contract is verified, but HC-08 is still open.
- [ ] Own the optional NetCo adapter and batch exchange, with Fatma owning settlement decisions. The three live mock billers are required.
- [ ] Run full-stack **HC-02** (ElectroCo timeout), **HC-03** (AquaCo refusal, release, and SMS), **HC-06** (duplicate TopUpNet callback settles once), and **HC-08** (new provider through Payment Processing). CI verifies refusal and hold release with a stub, and one capture on replay of a signed TopUpNet callback with a stub. It does not yet establish the full AquaCo + SMS path or the configured TopUpNet mock and receipt path. See the [payment runtime integration tests](../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs).
- [x] Draft the module-communication ADR, ElectroCo v2 report material, and synthetic mock scenarios for the demo.
- [ ] Finish the **Adapter** and **Factory** course write-ups with before/after code and genuine AI prompt/critique evidence.
- [ ] **Shoot, edit, and export the eight-minute demo video.** Record a successful bill payment, Fatma demonstrating a refusal and hold release, and Mostafa showing the pipeline deploying.

## Fatma Abdallah — Payment Processing, Fraud, Reconciliation, and Architecture

- [ ] Build inquiry and expiring quotes, explicit price consent, customer and agent payments, original-response idempotency, fixed-invoice duplicate protection, and payment history.
- [x] Implement and unit-test the payment state machine, dispatch/status-check policy, and fraud/limit rules in Domain/Application.
- [x] Wire payment creation and PostgreSQL hold/capture/release. CI proves hold before dispatch, ElectroCo v1 capture, and hold release on stubbed refusal.
- [ ] Verify unattended dispatch/status checks and the full HC-02 `Unknown` → later capture path on the running stack.
- [ ] Build the support payment timeline and discrepancy screens. Own optional support block/unblock and limit editing. Own the completed-payment dispute workflow if it ships, using Yehia's compensation interface. Own optional daily finance reporting.
- [x] Implement settlement-file validation, matching, and discrepancy rules in Domain/Application.
- [x] Wire signed callback and reconciliation evidence into Payment Processing. Controlled integration tests cover one capture on callback retry and conflicting evidence without a second debit.
- [ ] Verify the intended broker-backed reconciliation intake and restart/replay path in the running stack.
- [x] Verify **HC-01** with the ElectroCo v1 HTTP mock and PostgreSQL, and **HC-07** in a controlled API/PostgreSQL test with a refusing stub and RabbitMQ disabled. See the [payment runtime integration tests](../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs).
- [ ] Preserve the **payment idempotency** TDD commit sequence and document **State** and **Chain of Responsibility**.
- [ ] Write the architecture-style and data-ownership ADRs and coordinate all three ADRs. Write the one-page analysis of performance, availability, and modifiability. Present a refused payment and show that the held funds were returned in the demo.
- [ ] Assemble, edit, and export the **final PDF (maximum 15 pages)**. Include team roles, architecture, pattern catalogue, test and coverage results, pipeline, ElectroCo v2 evidence, deployment comparison, and AI lessons backed by prompt-log counts. Deliver the PDF to Mahmoud for submission and demonstrate a successful payment in the video.

## Mostafa Mohamed — Notifications, Quality, DevOps, 

**THIS IS ON LOCAL DEPLOYEMNT**

- [ ] Build mock SMS and push receipts for successful and refused payments, templates, delivery status, independent retries, and deduplication. Own device/destination management and any optional email channel. Run notifications inside the monolith first, then move delivery behind the broker. Own the shared outbox publisher and broker setup.
- [x] Run the API/PostgreSQL integration harness in CI against a disposable migrated database: 86 integration tests passed with zero skips on the verified baseline above.
- [x] Enforce the **above 70% Domain line coverage** gate; the verified baseline reached 89.81%.
- [ ] Collect release evidence for all eight hard cases, **100 payments/sec for one minute** (accepted and completed throughput), provider isolation, audit links, and worker restart/replay.
- [ ] Own **HC-05**. Service-level tests cover four failed SMS attempts and one push for a synthetic completed payment; verify the actual payment → outbox → RabbitMQ → notification path, and preserve the **notification retry** TDD commit sequence.
- [ ] Provide Dockerfiles for runnable components and one full-stack Compose setup. Make CI build, lint, run tests, report coverage, and build images on every push. Deploy from `main` to the team's local host, apply migrations, run health and synthetic-payment checks, and document rollback.
- [ ] Own the two-command README and the one-page comparison of the local deployment with two cloud options, covering cost, scaling, and risk. Supply test, coverage, and deployment evidence for the PDF.
- [ ] Demonstrate the pipeline deploying in Mahmoud's recording. Coordinate the verified release commit and `final` tag.

## Shared handoffs and release checks

- [ ] **Transaction ownership:** Yehia owns ledger writes; Fatma owns payment settlement; Mahmoud supplies normalized biller evidence; Mostafa publishes committed events. Reserve principal plus fee and send only principal after commit. Commit financial effects, state transitions, audit, and outbox together.
- [ ] **Implementation minimums:** Yehia tracks the six core modules, three live mock billers, at least 10 migrated tables, at least 20 documented REST operations, and the working client. Yehia coordinates the migration chain; Mostafa verifies it in CI and deployment.
- [ ] **Test evidence:** All eight hard cases pass. Preserve the failing-test → implementation → cleanup commits for the three selected TDD features.
- [ ] **Design evidence:** Each pattern owner provides the problem, before code, AI refactoring prompt and answer, team critique, final code, and folder mapping. Each of the three ADRs compares at least two options and explains the trade-offs.
- [ ] **Prompt log and review:** Everyone contributes to the [prompt log](../docs/Prompt-log.md): at least five new entries documenting at least five AI suggestions the team rejected or fixed, with reasons. Each PR gets a teammate review.
- [ ] **Submission:** Mahmoud submits the final PDF and demo as required by the course. Verify that `final` points to the tested Phase 2 release; the older checklist recorded a Phase 1 tag, and its current target is not verified. Everyone prepares to explain their own work and implement a small live change with a test.
