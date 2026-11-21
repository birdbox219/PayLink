# PayLink — remaining Phase 1 tasks

**Due: 25 November 2026.** The [requirements](../docs/requirements.md) and [six editable diagrams](../docs/design/README.md) already exist. This checklist covers the remaining work and evidence for the `phase-1` submission.

## 1. Prove the project can start

**“Runnable” means a teammate can start a fresh copy on demand.** For Phase 1, the course asks for an empty application and database that start together. The API can simply answer a health request. It needs to run during verification or a demo, not continuously, and does not need a public URL. Wallets, payments, biller settlement and the customer UI are Phase 2 implementation work.

- [x] Scaffold the .NET 10 solution and single ASP.NET Core API (`/api/system/info`, live and database readiness probes).
- [x] Add the API Dockerfile, Compose file for the API and PostgreSQL 17, `.env.example` and [startup instructions](../README.md).
- [x] Add the baseline xUnit fee test, including `105.00 EGP × 1.5% = 1.58 EGP`. Retain the hosted test report as execution evidence.
- [ ] Meet **PayLink's own foundation design** beyond the course minimum: apply the initial schema migration, extend `/health` from a database query to a schema readiness check, add `/swagger` UI for the OpenAPI document, and provide independently startable ElectroCo, AquaCo and TopUpNet mock stubs with health checks.
- [x] Verify the starter API and PostgreSQL on a separate Docker host from a fresh Git archive. Commit `2b9f00b`: all five HTTP probes passed. See the [VM verification record](../docs/remote-development.md#verification-record).
- [ ] Confirm a known database record survives a restart. Check each biller mock when added and repeat the clean-checkout run on the submission commit.

## 2. Complete the evidence

- [ ] Fill in team names, student IDs and rotating leads in the SRS. Review the six diagrams against the SRS and record any actual corrections.
- [ ] Write `docs/prompt-log.md` with at least five genuine entries (date, author, stage, tool/model, prompt, answer summary, verdict and reason). Include two cases where the first answer was wrong and an improved prompt corrected it.
- [x] Add `.github/workflows/ci-cd.yml` with hosted `build-lint-test` and `docker-verify` jobs on pushes and pull requests. Verify the actual result on the submission commit.
- [x] Commit and publish the starter foundation to private `main`. [Hosted CI passed for `2b9f00b`](https://github.com/birdbox219/PayLink/actions/runs/44899578360).
- [ ] Prepare one Phase 1 PDF report covering the requirements, design, DevOps verification and prompt log.

## 3. Submit the verified revision

- [x] Create the private [PayLink repository](https://github.com/birdbox219/PayLink).
- [ ] Grant instructor/TA access, protect `main`, and require a teammate's PR approval and passing checks.
- [ ] Confirm the pipeline passes on the submission commit and the clean-checkout startup succeeds for a teammate. Tag that exact commit `phase-1` and make the tag available to the graders.
- [ ] Upload the Phase 1 PDF to the course page by the deadline. Confirm the report and tag refer to the same revision.
