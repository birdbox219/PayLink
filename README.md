# PayLink

PayLink provides a React and TypeScript browser client, an ASP.NET Core 10 API, PostgreSQL 17, RabbitMQ and simulated billers. The web client forwards API calls on the same origin.

[Role guides and human acceptance](docs/release/acceptance.md) · [API guide](docs/release/api.md) · [Verification index](docs/release/traceability.md) · [Readiness and operations](docs/release/readiness.md) · [Staff provisioning and settlement](docs/backend-operations.md)

## Quick start

Use a machine with Docker running **Linux containers** and the `docker compose` command (v2 or newer). This can be your Windows, macOS or Linux workstation. **Docker on a VM or server?** Follow the [SSH runbook](docs/remote-development.md) to copy a revision, run Compose on that host and open the API from your workstation. The first build needs network access to pull images and NuGet packages.

1. Open the repository root **on the machine running Docker**. For a new checkout, run `git clone https://github.com/birdbox219/PayLink.git` (requires private-repo access), then `cd PayLink`. Check `docker info` and `docker compose version` before building.
2. On a new stack with Bash and OpenSSL, run `bash scripts/local-secrets.sh` to generate private local settings. For manual setup, copy `.env.example` to `.env` using your editor or file manager. Set `POSTGRES_PASSWORD` and `PAYLINK_API_PASSWORD` to two different generated passwords. Keep `.env` private and reuse it for subsequent starts.
3. Set the JWT issuer, audience, signing key and independent mock signing secrets when configuring manually. From the repository root, run:

```sh
docker compose --profile topupnet config --quiet
docker compose --profile topupnet up --build -d
```

### Verify startup

Run `docker compose ps` and wait for PostgreSQL to be healthy and the API to be running. Open these URLs on the Docker host (or through the SSH tunnel):

| URL | Expected result |
|---|---|
| [Web client](http://127.0.0.1:3000/) | Register a customer or sign in with a provisioned staff account. |
| [Liveness](http://127.0.0.1:8080/health/live) | `200 Healthy`: the API process responds, even independently of database readiness. |
| [Readiness](http://127.0.0.1:8080/health/ready) or [its alias](http://127.0.0.1:8080/health) | `200 Healthy`: the API authenticated to PostgreSQL and executed `SELECT 1`. A failing check returns 503. |
| [System info](http://127.0.0.1:8080/api/system/info) | JSON with `service: "PayLink API"`, phase and UTC timestamp. |
| [OpenAPI](http://127.0.0.1:8080/openapi/v1.json) | JSON describing the REST API and schemas; interactive UI at [Swagger](http://127.0.0.1:8080/swagger/index.html). |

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

[GitHub Actions](.github/workflows/ci-cd.yml) checks .NET formatting, build, domain coverage, integration tests, dependency/secret security scans, operational upgrade and rotation drills, and browser/accessibility/restore verification. See [verification and operations](docs/release/readiness.md) for commands, [compose.observability.yaml](compose.observability.yaml) for local Prometheus/Grafana/Loki/Alertmanager dashboards, and outstanding human release gates.
