# PayLink

PayLink currently contains one ASP.NET Core **.NET 10** API (`src/PayLink.Api`) and PostgreSQL 17. Use any editor or operating system. Docker builds the API with the SDK image, so a host .NET SDK is needed only if you want to build or debug the project outside Docker.

## Quick start

Use a machine with Docker running **Linux containers** and Compose v2. This can be your Windows, macOS or Linux workstation, or a separate Docker host. The first build needs network access to pull images and NuGet packages.

1. Open the repository root **on the machine running Docker**. If that is another machine, clone or sync the project there first (see [remote development](docs/remote-development.md)).
2. On first use, copy `.env.example` to `.env` using your editor or file manager. Set `POSTGRES_PASSWORD` and `PAYLINK_API_PASSWORD` to two different generated passwords. Keep `.env` private and reuse it for subsequent starts.
3. From the repository root, run:

```sh
docker compose config --quiet
docker compose up --build -d
```

Open [readiness](http://127.0.0.1:8080/health) on the Docker host (or through a tunnel). Expect HTTP 200 and `Healthy`: `/health` and `/health/ready` execute `SELECT 1` as `paylink_api`. `/health/live` checks only the API process. [System info](http://127.0.0.1:8080/api/system/info), [OpenAPI JSON](http://127.0.0.1:8080/openapi/v1.json) and [sample requests](PayLink.http) are also available. Only the API is published, on loopback; the database stays inside Compose.

Use `docker compose logs paylink-api postgres` for diagnostics and `docker compose stop` to stop while keeping data. The database creates its logins on first initialization of the named volume; editing `.env` later does not rotate existing credentials.

[GitHub Actions](.github/workflows/ci-cd.yml) runs on pushes and pull requests using hosted Linux runners. `build-lint-test` verifies formatting, builds the .NET 10 solution and runs its domain tests with coverage. `docker-verify` builds the API image, starts PostgreSQL and checks readiness, system info and OpenAPI. Neither job depends on a developer VM or deploys to one.

The [solution guide](docs/project-structure-and-solution.md) describes the target architecture; see the [remaining Phase 1 tasks](tasks/phase-1-remaining.md) for outstanding work.
