# PayLink — Phase 2 Mahmoud implementation plan

**Owns:** Biller Catalog and its admin screen, provider adapters and mock billers, ElectroCo v2, integration evidence, and demo production/submission. See [team assignments](phase-2.md), [SRS §§4–9](../docs/requirements.md#4-integration-contracts), [solution guide](../docs/project-structure-and-solution.md), and [design index](../docs/design/README.md).

**Verified baseline (`2026-12-18`, `main` `7a16ca2`, PR #105 + PR #106):** [CI run `50285657749`](https://github.com/birdbox219/PayLink/actions/runs/50285657749) passed **154 domain and 109 integration tests (263 total, zero skipped)**, **82.67% Domain line coverage**, **19 frontend tests**, **185 API contract entries**, **Chromium Playwright E2E + axe-core**, security/privacy scans, and operational rehearsals (`upgrade.sh`, `rotate-secrets.sh`, `crash-window.sh`, `faults.sh`). Live deployment verified on `birdbox` (`paylink-smoke`) with [scripts/seed-demo.py](../scripts/seed-demo.py).

## 1. Contracts & test baseline

- [x] Install .NET SDK 10 into `.dotnet/`, run PostgreSQL-backed integration tests in CI with zero skips, and integrate with Fatma through `IBillerGatewayPort` and `BillerWebhookController`.
- [x] Coordinate Application/Infrastructure scaffolding, EF migration chain, admin catalog authorization/audit, and React client integration across the team.

## 2. ElectroCo v1, AquaCo, TopUpNet, NetCo & Catalog Admin

- [x] Build ElectroCo REST (`v1`/`v2`), AquaCo SOAP XML, and TopUpNet async mock servers and adapters with delay/refusal toggles, HMAC webhook verification, and settlement fixtures.
- [x] Build PostgreSQL-backed Biller Catalog, versioned admin create/edit/disable (`412` optimistic concurrency), and integrate `BillerCatalogAdmin` into the authenticated React app (`clients/paylink/`).
- [x] Verify **HC-02** (timeout -> `Unknown`), **HC-03** (refusal -> `Failed -> Refunded` + SMS), **HC-06** (duplicate signed callback single settlement), **HC-08** (extensible provider adapter & ElectroCo v2), and cross-provider isolation ([traceability.md](../docs/release/traceability.md), [biller-integration.md](../docs/biller-integration.md)).

## 3. Remaining documentation, demo & submission

- [x] Finish **Adapter** and **Factory** pattern notes (problem, before code, AI refactoring prompt/answer, critique, final code, folder mapping) in [pattern-catalogue.md](../docs/design/pattern-catalogue.md) and [final-report.md](../docs/report/final-report.md), plus exported [PayLink-Phase2-Final-Report.pdf](../docs/report/PayLink-Phase2-Final-Report.pdf).
- [ ] **Shoot, edit, and export the 8-minute demo video:** successful bill payment through mock biller, Fatma demonstrating refused payment + hold refund, and Mostafa showing CI/CD pipeline deploying; verify playback.
- [ ] Submit the exported PDF and video per course requirements after verifying the `final` Git tag on `main`.
