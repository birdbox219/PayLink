# PayLink

PayLink is an electronic bill-payment and digital-wallet platform built with **ASP.NET Core 10**, **PostgreSQL 17**, **RabbitMQ 4**, **React + TypeScript (Vite)**, and simulated biller servers (**ElectroCo v1/v2**, **AquaCo**, **TopUpNet**, plus **NetCo** daily CSV settlement). The React web client proxies API traffic on the same origin through nginx.

[Phase 2 Report (PDF)](docs/report/PayLink-Phase2-Final-Report.pdf) · [Report Source](docs/report/final-report.md) · [Phase 2 checklist](tasks/phase-2.md) · [Role guides & UAT scripts](docs/release/acceptance.md) · [API guide](docs/release/api.md) · [Verification index](docs/release/traceability.md) · [Readiness & rollback](docs/release/readiness.md) · [Operations](docs/backend-operations.md)

---

## Quick start (2 commands)

Run these on any machine with **Docker** (Linux containers) and **Docker Compose v2+** from the repository root:

```sh
bash scripts/local-secrets.sh
docker compose --profile topupnet up --build -d
```

> **Windows note:** Run the commands above in **Git Bash** or **WSL** (or in PowerShell, copy `.env.example` to `.env`, set random secrets, and run `docker compose --profile topupnet up --build -d`). Wait until `docker compose ps` shows `postgres` healthy and `paylink-api` running.

---

## Open & test the app yourself (mock developer accounts)

Run the idempotent dev seeder once the stack is healthy:

```sh
python3 scripts/seed-demo.py
```

*(If deploying under a named Compose project such as `paylink-smoke`, pass `PAYLINK_COMPOSE_PROJECT=paylink-smoke python3 scripts/seed-demo.py`.)*

> **Dev/mock credentials only:** The accounts below are **synthetic `@example.org` test identities** created through the standard staff CLI, agent provisioning API, registration API, and simulated card top-up (`tok_visa_ok`). Never seed these accounts into a production database.

### Mock developer accounts

| Role | Email | Password | Phone | Starting wallet | Notes |
|---|---|---|---|---|---|
| **Admin / Finance** | `admin@example.org` | `PLdemo!26-Admin` | `01088000001` | — | Manages biller catalog, pricing versions, agents, NetCo reconciliation, and daily finance reports |
| **Support** | `support@example.org` | `PLdemo!26-Support` | `01088000002` | — | Reviews KYC requests, refunds/disputes, discrepancies, and account blocks |
| **Auditor** | `auditor@example.org` | `PLdemo!26-Auditor` | `01088000003` | — | Read-only audit trail and integrity inspection |
| **Verified Agent** | `agent@example.org` | `PLdemo!26-Agent` | `01088000004` | `500.00 EGP` float | Performs customer cash-in and walk-in bill sales (`40%` fee commission) |
| **Customer 1** | `client@example.org` | `PLdemo!26-Client` | `01088000005` | `700.00 EGP` | Basic KYC tier (`5,000 EGP`/day limit); ideal for bill payments and cash-in |
| **Customer 2** | `user@example.org` | `PLdemo!26-User` | `01088000006` | `250.00 EGP` | Second customer account for ownership/isolation checks |

- **Walk-in buyer without a wallet (agent terminal test):** phone `01099999999` (payment debits the agent's float, never a customer wallet).

### Ready-to-use test scenarios

| Scenario | Where / Input | Expected behavior (default pricing) |
|---|---|---|
| **Simulated card top-up (OK / Decline)** | Wallet top-up: card token `tok_visa_ok` / `tok_decline` | Credits wallet once (`tok_visa_ok`) or rejects with unchanged balance (`tok_decline`) |
| **Electricity bill (ElectroCo)** | Bill pay: `METER-001` | Principal `350.00 EGP` + fixed fee `2.50 EGP` = `352.50 EGP` |
| **Water bill (AquaCo SOAP XML)** | Bill pay: `WATER-001` | Principal `125.00 EGP` + fixed fee `2.50 EGP` = `127.50 EGP` (~3s delay by default) |
| **Mobile recharge (TopUpNet async)** | Phone `01012345678`, `67.00` or `105.00` EGP | `67.00` -> `1.01 EGP` fee (`1.5%`, min `1 EGP`); `105.00` -> `1.58 EGP`; settles via signed callback |
| **Internet bill (tiered fee)** | Account `NET123`, `200.00` or `200.01` EGP | `200.00` -> `2.00 EGP` fee; `200.01` -> `4.00 EGP` fee |
| **Agent cash-in** | Signed in as Agent: customer phone `01088000005`, `10.00` EGP | Agent float `-10.00 EGP`, `client@example.org` `+10.00 EGP`, `0` commission |
| **Walk-in sale** | Signed in as Agent: AquaCo `WATER-001`, buyer `01099999999` | Debits agent float `127.50 EGP`; credits agent commission `1.00 EGP` on completion |
| **ElectroCo v2 switch** | Set `ELECTROCO_API_VERSION=2` in `.env` and restart | Uses renamed fields, integer piasters, and HMAC request signatures transparently |

### Service URLs

| Service | URL (on Docker host or via SSH tunnel) |
|---|---|
| **Web Client (React UI)** | http://127.0.0.1:3000/ |
| **Swagger UI** | http://127.0.0.1:8080/swagger/index.html |
| **OpenAPI Spec** | http://127.0.0.1:8080/openapi/v1.json |
| **API Health (Live / Ready)** | http://127.0.0.1:8080/health/live · http://127.0.0.1:8080/health/ready |
| **System Info** | http://127.0.0.1:8080/api/system/info |
| **RabbitMQ Management** | http://127.0.0.1:15672/ (credentials in `.env`) |

*(Mock health endpoints run on loopback ports `5001` ElectroCo and `5002` AquaCo. See [PayLink.http](PayLink.http) for raw REST examples and [backend operations](docs/backend-operations.md) for staff provisioning, settlement signing, and HTTPS staging.)*

---

## Testing on the team VM (Windows + SSH)

Configure `.paylink.env` once from [.paylink.env.example](.paylink.env.example), then run from PowerShell:

```powershell
.\scripts\tunnel.ps1          # forwards BOTH http://127.0.0.1:3000/ (Web) and :8080 (API/Swagger)
.\scripts\tunnel.ps1 -Status  # verify tunnel & health
.\scripts\tunnel.ps1 -Stop    # close tunnel when done
```

To deploy the latest committed revision to the VM without wiping its database volume and prune old release directories:

```powershell
.\scripts\deploy.ps1 -Prune
```

To seed or verify the 6 mock accounts on a named VM Compose project (`paylink-smoke`), SSH to the VM inside the deployed `~/paylink-*` folder and run:

```sh
PAYLINK_COMPOSE_PROJECT=paylink-smoke python3 scripts/seed-demo.py
```

See the [SSH remote-development runbook](docs/remote-development.md) and `scripts/deploy.sh` for macOS/Linux hosts.

---

## Course deliverables & repository map (Phase 1 & Phase 2)

| Deliverable / Topic | Location in repository |
|---|---|
| **SRS (42 User Stories, 12 NFRs, Hard Cases)** | [docs/requirements.md](docs/requirements.md) · [Requirements_Pack.pdf](docs/Requirements/Requirements_Pack.pdf) |
| **UML / PlantUML Diagrams (Use-Case, Class, Sequence, State, ER)** | [docs/design/README.md](docs/design/README.md) · [docs/design/*.puml](docs/design/) |
| **Architecture Decision Records (ADRs 001–003)** | [docs/adr/README.md](docs/adr/README.md) · [docs/adr/](docs/adr/) |
| **Design Pattern Catalogue & Quality Analysis** | [docs/design/pattern-catalogue.md](docs/design/pattern-catalogue.md) · [docs/design/quality-attributes-analysis.md](docs/design/quality-attributes-analysis.md) |
| **Biller Integration & ElectroCo v2 Evidence** | [docs/biller-integration.md](docs/biller-integration.md) · [mocks/PayLink.MockBillerHost/](mocks/PayLink.MockBillerHost/) |
| **AI Collaboration Prompt Log** | [docs/Prompt-log.md](docs/Prompt-log.md) |
| **Phase 2 Report (PDF & Source) & Task Tracking** | [PayLink-Phase2-Final-Report.pdf](docs/report/PayLink-Phase2-Final-Report.pdf) · [final-report.md](docs/report/final-report.md) · [tasks/phase-2.md](tasks/phase-2.md) |
| **Requirements Traceability, Security, Load & Readiness** | [traceability.md](docs/release/traceability.md) · [security.md](docs/release/security.md) · [performance.md](docs/release/evidence/performance.md) · [readiness.md](docs/release/readiness.md) |
| **Observability Stack (Prometheus, Grafana, Loki, Alertmanager)** | [compose.observability.yaml](compose.observability.yaml) · [infra/observability/](infra/observability/) |
| **CI/CD Pipeline (5 Jobs)** | [.github/workflows/ci-cd.yml](.github/workflows/ci-cd.yml) |

---

## Day-to-day Compose commands

If you launched a named project (`paylink-smoke`), pass `-p paylink-smoke` to every `docker compose` command so you target the same containers and PostgreSQL volume:

| Task | Command |
|---|---|
| Check container health & logs | `docker compose logs --tail=100 paylink-api postgres` |
| Stop containers (keep database volume) | `docker compose stop` |
| Resume stopped containers | `docker compose start` |
| Rebuild after code edits | `docker compose --profile topupnet up --build -d` |
| Open PostgreSQL shell | `docker compose exec postgres psql -U postgres -d paylink -c "SELECT current_database();"` |

Keep the generated `.env`: PostgreSQL stores passwords in its volume on first init, so editing `.env` later does not change existing DB logins (use `tests/operations/rotate-secrets.sh` as reference for rotation). See [readiness & rollback](docs/release/readiness.md) for backup restore, crash-window, upgrade, security, and observability verification drills.
