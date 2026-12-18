# Release readiness and recovery

**Decision pending.** Keep #35–43 open until their child acceptance criteria are verified. The [index](traceability.md) maps all 42 stories, 12 quality requirements and 16 hard and acceptance cases. Passing automation alone cannot authorize a release.

## System boundary

```mermaid
flowchart LR
  Browser -->|HTTPS on staging| Gateway[Caddy]
  Gateway --> Web[nginx and React]
  Web -->|same origin| API[ASP.NET Core]
  API -->|restricted role| DB[(PostgreSQL)]
  API -->|held payment| Worker[Dispatch worker]
  Worker --> Providers[ElectroCo, AquaCo and TopUpNet]
  Providers -->|signed callback or status| API
  Finance -->|NetCo signed manifest| API
  DB --> Outbox
  Outbox --> RabbitMQ
  RabbitMQ --> Receipts[Receipt consumers]
```

```mermaid
erDiagram
  USERS ||--o{ WALLETS : owns
  WALLETS ||--o{ PAYMENTS : funds
  PAYMENTS ||--o{ PAYMENT_STATE_TRANSITIONS : records
  PAYMENTS o|--o{ JOURNALS : produces
  JOURNALS ||--|{ LEDGER_ENTRIES : contains
  POSTING_ACCOUNTS ||--o{ LEDGER_ENTRIES : receives
  PAYMENTS ||--o{ DISPUTE_CASES : reviewed
```

Join audit evidence by event or payment reference. Run the Cairo integrity report to verify links. The diagrams show ownership and logical flow. The EF migrations define physical constraints. See [API contracts](../../tests/e2e/api.txt) and the live OpenAPI document for request types.

## Regression gate

Use a disposable Linux Docker host with Compose 2.24.4+, .NET 10, Node 22 and Python 3.11+. Follow [CI](../../.github/workflows/ci-cd.yml) for the dedicated PostgreSQL test database, API role, migrations, test environment and coverage checks. Running dotnet test without those variables can skip database cases.

```bash
(cd clients/paylink && npm ci && npm run build && npm test)
bash scripts/local-secrets.sh
docker compose --profile topupnet up -d --build
curl -fsS http://127.0.0.1:8080/openapi/v1.json | python3 tests/e2e/contract.py
python3 -m pip install playwright==1.55.0
python3 -m playwright install --with-deps chromium
bash tests/e2e/compose.sh
bash tests/operations/restore.sh "$(docker compose ps -q postgres)"
```

The browser suite creates accounts and consumes fixed invoices. Use an empty project and private credentials for each run. In an isolated CI checkout only, remove that project's disposable volumes with `docker compose --profile topupnet down -v`. Never run this cleanup on retained data. Diagnostics report failed locators and accessibility selectors. Avoid HAR files, traces and full page dumps containing session or identity data.

## Local staging and rollback

On a dedicated local machine use a unique Compose project and secrets. The override publishes only 127.0.0.1:8443. The gateway uses a local CA, separate from public trust. Keep its private key in the gateway volume.

```bash
bash scripts/local-secrets.sh .env.staging
stage=(docker compose -p paylink-stage --env-file .env.staging --profile topupnet -f compose.yaml -f compose.staging.yaml)
"${stage[@]}" config --quiet
"${stage[@]}" up -d --build
"${stage[@]}" cp gateway:/data/caddy/pki/authorities/local/root.crt /tmp/paylink-stage-root.crt
curl --cacert /tmp/paylink-stage-root.crt -fsS https://localhost:8443/health/ready
```

Verify the certificate through the authorized operator before trusting it in an isolated browser profile. Use the staff procedure in [operations](../backend-operations.md) with the same Compose arguments. Confirm client, API and database are all on the candidate revision. Rotate each protocol secret with its matching mock. Rotate database and RabbitMQ credentials within those services before replacing the corresponding application secrets. A changed env file alone cannot rotate a credential on an existing volume. Revoke sessions when rotating the JWT signing key.

For rollback, record the current and previous image IDs, deployment manifest, migration list and encrypted backup before rollout. Block new spending and pause dispatch. Compare the last good revision's expected schema to the current database. Only restore the previous images against a compatible schema. Otherwise restore to a separate environment and reconcile the gap first. Repeat readiness, role checks, one payment, its receipt and the integrity report. Preserve the failed candidate and incident evidence. Never reverse financial rows to force a green check.

## Recovery and monitoring

The restore script creates a fresh networkless database with separate credentials, streams a current logical backup into it and checks conservation, captures and holds. No worker connects. It destroys only its temporary destination. For a real recovery, retain the restored copy offline, record backup age and elapsed time, and inventory every dispatch from the backup cutoff onward. Compare original references with signed provider evidence. Reconcile confirmed outcomes through the existing reconciliation service. Quarantine discrepancies and leave missing outcomes held. Require finance review, no duplicate posting and a clean report before enabling dispatch. A successful database restore alone does not prove settlement-gap recovery.

Probe liveness and readiness separately. Use Admin → Finance → Check operations or the [observability overlay](../../compose.observability.yaml) (OpenTelemetry `/metrics`, Prometheus alert rules, Alertmanager, Loki + Promtail centralized logs, and Grafana Operations dashboard) to inspect broker, outbox, provider latency, delivery, ledger variance, and batch lag. `/metrics` is served internally on port 8080 and returns `404` on the `paylink-web` edge. Escalate any dead letters, late outbox, exhausted delivery or overdue batch to operations. Reconcile by reference before replay. Preserve the original identity. For ledger variance, stop affected money movements and escalate to finance. Never log authorization, cookies, raw identity, reset codes, payment bodies or signed files.

### Operational verification drills

- `bash tests/operations/verify-observability.sh`: Boots an isolated stack with `compose.observability.yaml`, validates `/metrics` web-edge isolation (`404`), passive security headers & cookie flags (`tests/operations/security-scan.py --check-auth`), Prometheus scraping, Alertmanager alert + silence acknowledgement, Loki log ingestion, Grafana dashboard provisioning, and `tests/operations/check-privacy.sh` (service logs + `pg_dump` + RabbitMQ queue scan).
- `bash tests/operations/rotate-secrets.sh`: Rehearses rotating `PAYLINK_AUTH_SIGNING_KEY` (previous JWT rejected `401`, fresh login `200`) and `TOPUPNET_SIGNING_SECRET` (stale webhook rejected `401`/`403`, fresh payment settles `Completed`), then verifies `tests/operations/check.sql`.
- `bash tests/operations/upgrade.sh`: Exercises upgrading `db-migrator`, `paylink-api`, and `paylink-web` against an existing populated PostgreSQL volume without losing balances, pending holds, or ledger integrity.
- `bash tests/operations/crash-window.sh`: Sends `SIGKILL` to `PayLink.Api` while a dispatched TopUpNet payment is in `SentToBiller`, restarts the API, replays delayed/duplicate callbacks, and verifies one `Capture` journal and a clean ledger (`tests/operations/check.sql`); paired with `Ac11CrashAfterProviderCommitRecoversViaStatusCheckWithSingleCapture` for synchronous biller status recovery.

## Evidence required before release

- [ ] Record candidate SHA, migration and immutable build digests. Confirm all required checks on that SHA and review failures and skipped cases.
- [ ] Review the [load runs](../../tests/load/README.md), independent outage tests, recovery window, security scan, access matrix and any exceptions. Capture redacted monitoring and alert evidence.
- [ ] Rehearse TLS, rollback, restoration with the settlement gap and authenticated smoke on staging. Record times and owners.
- [ ] Record the [six human sessions](acceptance.md) and retest affected scripts after fixes. Obtain dated product, engineering, finance, security and operations decisions.
- [ ] Only after authorization, tag and publish the approved revision, verify the deployed digest and repeat smoke. Record incident and rollback contacts.

### Local recovery rehearsal

Build the Release solution before running `bash tests/operations/faults.sh`. It creates its own temporary PostgreSQL and RabbitMQ containers and binds only local ports 18190, 18191, 18193, 55615 and 55616. Run it on a host without other load tests. It commits 101 holds before stopping the API, restarts the database, resumes dispatch, delays ElectroCo for twelve seconds and sends duplicate TopUpNet callbacks. The SMS mock returns a provider failure while registered push destinations stay active. The script restarts the broker and checks the resulting ledger before removing only its temporary resources. The SMS retry schedule remains unchanged.

The first local drill recorded all 100 healthy peer completions 15 seconds after the database was ready. The timed-out payment stayed held. The snapshot showed 100 captures, 101 holds, 100 delivered push notifications and 100 SMS retries. No journal imbalance or unmatched hold was found. This checks the first retry. The separate notification integration tests exercise exhaustion. The exercise did not race a live process crash between provider success and the first local success record.

### TLS smoke

For a restricted checkout, allow the container users to read the two nonsecret mount files `infra/postgres/01-api-role.sql` and `infra/staging/Caddyfile`. Keep both environment files private. The staging overlay keeps service-to-service requests on the internal Compose network when the host supplies a forward proxy. Verify that the only published port is the gateway's loopback HTTPS port.

Run the same browser journeys on an unused staging fixture with WEB_TLS=1. Trust the test CA only in an isolated browser profile. Set NODE_EXTRA_CA_CERTS to that certificate for the Playwright request helper. Use the staging project when provisioning accounts and supply FIXTURE_PASSWORD privately. The TLS browser test also checks the Secure attribute on both session cookies. Never disable certificate validation.

### Settlement gap drill

Run `python3 -B tests/load/restore_gap.py` after building the Release binaries on an isolated Docker host with PostgreSQL 17 available. Keep loopback ports 18290–18293 and 55617–55618 free. The drill uses two new databases and fresh secrets. It holds signed provider evidence in memory, takes the backup before confirmation and confirms the original payment. It restores the backup with dispatch disabled, verifies the pending state, replays the same signed evidence twice, verifies the journals, and restarts with dispatch enabled. The local run took 10 seconds from restore through verification. Both databases contained one funding journal, one hold and one capture.

Use only authenticated provider evidence for the original reference. If the signature has expired or evidence conflicts, keep funds held and obtain a fresh authenticated status or settlement result. Never regenerate a provider signature or replay a sale to resolve an unknown outcome. This local exercise does not measure retention or retrieval time from off-site backup storage.

### Automated staging gate

CI waits for the .NET and browser client jobs and the Compose regression suite. It uses the local image IDs for the tested revision. On Linux, install the Chromium dependencies, `libnss3-tools` and Playwright as above. With the freshly tested Compose images and TopUpNet profile on the same Docker host, pull `caddy:2.10-alpine` and run `bash tests/operations/staging.sh`. Supply the source Compose project name as the first argument if different from `paylink`. Do not use a shared Docker host. The script creates new keys, volumes and a temporary browser trust store. Only the local HTTPS gateway is published. It removes its own temporary project on exit.

The run log records pinned image IDs, health probes, browser results, ledger counts and recovery time. The script replaces the web image with a deliberately failing container, requires the HTTPS smoke to fail, restores the verified image and compares ledger checks. Locally, the full TLS journey passed, the two sales remained completed and the web rollback took two seconds. This exercises a web-only failure with an unchanged schema. The operations lead must coordinate any database repair with finance before resuming dispatch. A shared release still requires an approved target and release decision.

### Incident checks

The local staging regression stops RabbitMQ and requires both health probes to stay green while the Admin operations response reports an unavailable broker and unknown queue depths. It then starts RabbitMQ, stops PostgreSQL, requires readiness to return HTTP 503 and liveness to return HTTP 200, restarts PostgreSQL and compares the ledger again. The 18 December run passed. See [service log checks](security.md#local-canary-retest).

The loopback [test receiver](../../tests/operations/alerts.py) received the broker outage and a terminal delivery failure. It separately verified routing for overdue deliveries, exhausted delivery status and overdue batches from synthetic status fixtures. Together these checks took 0.64 seconds. This confirms local routing only. Verify detection latency, alert ownership and acknowledgement in the target monitoring service before release.

| Signal | Response |
|---|---|
| Broker unavailable, late outbox or dead letters | Operations checks connectivity, durable subscriptions and consumer errors. Preserve the outbox and deduplication IDs. Only replay after resolving the cause. |
| Receipt delay or failure | Support checks the destination and per-channel attempts. Never issue another payment to compensate for an undelivered receipt. |
| Overdue settlement | Finance obtains authenticated results for the affected batch. Keep unknown funds held. |
| Database not ready | Operations removes the instance from traffic, checks the restricted connection and migrations, then verifies journal and pending-work counts before routing traffic. |
