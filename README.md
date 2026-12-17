# PayLink

PayLink currently contains one ASP.NET Core **.NET 10** API (`src/PayLink.Api`) and PostgreSQL 17. Use any editor or operating system. Docker builds the API with the SDK image, so a host .NET SDK is needed only if you want to build or debug the project outside Docker.

## Phase 2 status

- The API supports registration, sessions, KYC, wallet and payment reads, biller catalog, and signed callback intake. Compose provides PostgreSQL 17 and three mock billers (TopUpNet is opt-in).
- See [backend operations](docs/backend-operations.md) for staff provisioning, NetCo batches, finance reports, delivery monitoring and client API updates.
- The payment state machine, fraud checks, dispatch/retry, reconciliation, and disputes are implemented in Domain/Application. Payment creation and the PostgreSQL hold/capture/release write path still need runtime wiring. Callback intake stores evidence; it does not settle a payment.
- [GitHub Actions run 49091560925](https://github.com/birdbox219/PayLink/actions/runs/49091560925) passed **120 Domain/Application tests and 49 integration tests, zero skipped**. PostgreSQL migrations and database-backed tests ran on a fresh database in the test job. The separate Compose smoke check did not execute a payment. See the [Phase 2 checklist](tasks/phase-2.md) and [engineering report](docs/report/final-report.md).

## Quick start

Use a machine with Docker running **Linux containers** and the `docker compose` command (v2 or newer). This can be your Windows, macOS or Linux workstation. **Docker on a VM or server?** Follow the [SSH runbook](docs/remote-development.md) to copy a revision, run Compose on that host and open the API from your workstation. The first build needs network access to pull images and NuGet packages.

1. Open the repository root **on the machine running Docker**. For a new checkout, run `git clone https://github.com/birdbox219/PayLink.git` (requires private-repo access), then `cd PayLink`. Check `docker info` and `docker compose version` before building.
2. On first use, copy `.env.example` to `.env` using your editor or file manager. Set `POSTGRES_PASSWORD` and `PAYLINK_API_PASSWORD` to two different generated passwords. Keep `.env` private and reuse it for subsequent starts.
3. From the repository root, run:

```sh
docker compose config --quiet
docker compose up --build -d
```

### Verify startup

Run `docker compose ps` and wait for PostgreSQL to be healthy and the API to be running. Open these URLs on the Docker host (or through the SSH tunnel):

| URL | Expected result |
|---|---|
| [Liveness](http://127.0.0.1:8080/health/live) | `200 Healthy`: the API process responds, even independently of database readiness. |
| [Readiness](http://127.0.0.1:8080/health/ready) or [its alias](http://127.0.0.1:8080/health) | `200 Healthy`: the API authenticated to PostgreSQL and executed `SELECT 1`. A failing check returns 503. |
| [System info](http://127.0.0.1:8080/api/system/info) | JSON with `service: "PayLink API"`, phase and UTC timestamp. |
| [OpenAPI](http://127.0.0.1:8080/openapi/v1.json) | JSON describing `GET /api/system/info`. Use this route for the current scaffold; `/swagger` UI is planned. |

The API is published on loopback port 8080; the database stays inside Compose. The ElectroCo and AquaCo mock health endpoints are on loopback ports 5001 and 5002. The TopUpNet mock is available through the `topupnet` Compose profile with `TOPUPNET_SIGNING_SECRET` set; apply the inbox migration before testing callback intake. [PayLink.http](PayLink.http) includes catalog requests.

### Day-to-day commands

Run these in the directory containing `compose.yaml` and the original `.env`. If you launched with `-p paylink-smoke`, use `docker compose -p paylink-smoke` instead of `docker compose` in **every** command so you operate on the same containers and database volume.

| Task | Command |
|---|---|
| Inspect startup or a 503 response | `docker compose logs --tail=100 paylink-api postgres` |
| Stop for the day; keep the database volume | `docker compose stop` |
| Resume the same stopped containers | `docker compose start` |
| Rebuild after updating source files | `docker compose up --build -d` |
| Check the database without installing a client | `docker compose exec postgres psql -U postgres -d paylink -c "SELECT current_database();"` |

The database creates its logins on first initialization of the named volume. Keep the original `.env`: editing it later does not rotate credentials already stored in PostgreSQL.

Editing on Windows with Docker on a VM or server? [Redeploy after editing](docs/remote-development.md#redeploy-after-editing-on-windows) sends the new commit and rebuilds in place without losing the database volume.

### Deploying to a VM or server

Configure `.paylink.env` once from [its template](.paylink.env.example) — host, key and Compose project — then:

```powershell
scripts/deploy.ps1      # package the current commit, rebuild on the host, check the endpoints
scripts/tunnel.ps1      # open http://127.0.0.1:8080/health from this workstation
```

`scripts/deploy.sh` is the macOS/Linux equivalent, and `scripts/tunnel.ps1 -Stop` closes the tunnel. See the [script reference](docs/remote-development.md#scripts) for the flags and what each step does.

[GitHub Actions](.github/workflows/ci-cd.yml) runs on pushes and pull requests using hosted Linux runners. `build-lint-test` verifies formatting, builds the .NET 10 solution, migrates a disposable PostgreSQL 17 database, and runs the full test suite with coverage. It fails if any tests are skipped. `docker-verify` builds the API image, starts PostgreSQL and checks readiness, system info and OpenAPI. Neither job depends on a developer VM or deploys to one.

The [solution guide](docs/project-structure-and-solution.md) describes the target architecture; see the [remaining Phase 1 tasks](tasks/phase-1-remaining.md) for outstanding work. Phase 2 decisions and current evidence are in the [ADR index](docs/adr/README.md), [pattern catalogue](docs/design/pattern-catalogue.md), and [quality-attribute analysis](docs/design/quality-attributes-analysis.md).

See [Biller catalog and mock integrations](docs/biller-integration.md) for the Phase 2 catalog migration, mock controls, and ElectroCo v2 configuration.
