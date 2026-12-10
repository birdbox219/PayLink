# Run PayLink on a remote Docker host

**Workstation:** edit the code, use Git, and open the browser. **Docker host:** build the image, run Compose, and store `.env` and the database volume. Your workstation needs an SSH client for this workflow, not Docker or the .NET SDK. If Docker is local, use the [README quick start](../README.md#quick-start) instead.

## Scripts

Two scripts remove the repeated typing. Both read `.paylink.env` at the repository root, so configure it **once**:

```powershell
Copy-Item .paylink.env.example .paylink.env    # Windows
```

```sh
cp .paylink.env.example .paylink.env           # macOS / Linux
```

Set `PAYLINK_SSH_HOST` (an SSH alias or `user@host`), `PAYLINK_SSH_KEY`, and `PAYLINK_COMPOSE_PROJECT`. Keep the project name stable — it owns the database volume. `.paylink.env` is gitignored.

| Task | Command |
|---|---|
| Deploy the current commit | `scripts/deploy.ps1` (Windows) or `scripts/deploy.sh` (macOS/Linux) |
| Commit already pushed, deploy anyway | same command; a push alone never updates the host |
| Also delete older release directories | `scripts/deploy.ps1 -Prune` |
| Open the browser tunnel | `scripts/tunnel.ps1`, then open `http://127.0.0.1:8080/health` |
| Check or close the tunnel | `scripts/tunnel.ps1 -Status`, `scripts/tunnel.ps1 -Stop` |

`deploy` refuses to run with uncommitted changes, because `git archive` sends committed files only; `-Force` (`--force` for the shell script) deploys HEAD anyway. It then:

1. packages HEAD and copies it to a fresh `~/paylink-<rev>.XXXXXX` directory on the host;
2. reuses the live deployment's `.env`, or generates one on a first run;
3. runs `sudo docker compose -p <project> up --build -d` through `ssh -t`, so the `sudo` password prompt appears in your terminal;
4. checks `/health/live`, `/health/ready`, `/api/system/info` and `/openapi/v1.json`, and exits non-zero if any check fails.

Use `-NoVerify` (`--no-verify`) to skip step 4. Add `-Push` to push `HEAD` first. The scripts never store your `sudo` password.

## Resume the existing Windows → VM setup

For the previously verified deployment only, the SSH alias is `birdbox`, the key is `paylink_vm`, and the Compose project is `paylink-smoke`. **Do not create another folder or regenerate `.env` to resume this deployment.**

1. In Windows PowerShell, connect and forward the browser port in one command:

   ```powershell
   ssh -i "$HOME/.ssh/paylink_vm" -L 8080:127.0.0.1:8080 birdbox
   ```

2. **In the remote Linux shell** opened by SSH:

   ```sh
   cd ~/paylink-2b9f00b.9bePfI
   sudo docker compose -p paylink-smoke ps
   sudo docker compose -p paylink-smoke up --build -d
   curl -fsS http://127.0.0.1:8080/health
   ```

   Enter the VM password at the `sudo` prompt **in your terminal**. If the API has just started, allow a few seconds for the health check to respond. If the services are already running and the source is unchanged, `ps` and the health request are enough.

3. Keep SSH open. On Windows, open [system info](http://127.0.0.1:8080/api/system/info) or [OpenAPI](http://127.0.0.1:8080/openapi/v1.json). Closing SSH closes the tunnel; the detached containers keep running. To stop the stack, run `sudo docker compose -p paylink-smoke stop` in the same remote directory.

## First run on another machine

### 1. Check SSH and Docker separately

From the workstation, run `ssh YOUR_USER@YOUR_HOST`. Use your own address or SSH alias; for a nondefault SSH port add `-p PORT`. **On the remote host**, run `docker compose version` and `docker info`. An SSH login alone does not grant access to the Docker daemon. If your account needs `sudo`, use `sudo docker compose …` interactively for the Docker commands below.

Password login is sufficient for an interactive session. For key-based access, generate a key **on the workstation** (`ssh-keygen -t ed25519 -f ~/.ssh/paylink_vm`), then add **only the `.pub` line** to the remote user's `~/.ssh/authorized_keys`. With an existing password-authenticated Linux session, run `mkdir -p ~/.ssh && chmod 700 ~/.ssh`, append the public line using a text editor, then `chmod 600 ~/.ssh/authorized_keys`. Never copy the private key to the host. For an encrypted key, unlock it in the workstation's SSH agent before non-interactive commands. Verify from the workstation:

```sh
ssh -o BatchMode=yes -i ~/.ssh/paylink_vm YOUR_USER@YOUR_HOST hostname
```

### 2. Put a known revision on the Docker host

If the host has Git and private-repo access, clone the repository there and use the checkout as the working directory. Otherwise, send a Git archive from your workstation. This PowerShell example works with a private repo **without granting GitHub access to the VM**. Substitute an empty destination on first use:

```powershell
$remote = 'YOUR_USER@YOUR_HOST'
$key = "$HOME/.ssh/paylink_vm"    # Omit -i $key below if using the default key/agent.
$rev = git rev-parse --short HEAD
$bundle = Join-Path $env:TEMP "paylink-$rev.tar.gz"
git archive --format=tar.gz -o $bundle HEAD
ssh -i $key $remote 'mkdir -p ~/paylink'
scp -i $key $bundle "${remote}:paylink-source.tar.gz"
ssh -i $key $remote 'tar -xzf ~/paylink-source.tar.gz -C ~/paylink'
```

`git archive HEAD` includes committed files only: save **and commit** intended changes before packaging. No `.git` directory, local `.env` or SSH keys are needed for the build. The project tree must be on the Docker host because Compose bind-mounts `infra/postgres/01-api-role.sql`.

### 3. Configure once, then launch

In the remote shell, enter the project directory (`cd ~/paylink` for the archive example). On a **new** Linux deployment, the following creates `.env` with two independent random passwords if it does not already exist:

```sh
if [ ! -e .env ]; then
  (umask 077 && printf 'POSTGRES_PASSWORD=%s\nPAYLINK_API_PASSWORD=%s\n' \
    "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env)
fi
docker compose config --quiet
docker compose up --build -d
docker compose ps
curl --fail http://127.0.0.1:8080/health
```

Alternatively, copy `.env.example` to `.env` and fill in both values privately. Keep `.env`, the directory and the Compose project name consistent across runs. For a separately named stack, add `-p NAME` to every Compose command, as in the verified example. Only one stack can bind the same host port at once.

### 4. Open the API from your workstation

In a workstation terminal, forward a local port to the **remote host's loopback** and leave the session open:

```sh
ssh -N -L 8080:127.0.0.1:8080 YOUR_USER@YOUR_HOST
```

Add `-i` and the key path if required. Open `http://127.0.0.1:8080/health` locally. If local port 8080 is busy, use `-L 18080:127.0.0.1:8080` and browse to port 18080. If it fails, test the URL **on the host first**: a remote 503 points to database readiness; a successful remote response but failed local response points to the tunnel or local port. See the [operations commands](../README.md#day-to-day-commands) for logs and restart instructions.

## Redeploy after editing on Windows

Windows holds the source; the VM holds the containers, the image and the database volume. A redeploy sends the new revision to the VM and rebuilds the image there. **Commit first:** `git archive` sends committed files only, so uncommitted edits never reach the VM. A GitHub push runs CI but does **not** update the VM.

**Fastest path:** [configure `.paylink.env` once](#scripts), then run `scripts/deploy.ps1`. The manual steps below are the equivalent, and show what the script does.

### Manual steps for the verified setup (`birdbox`, project `paylink-smoke`)

**1. From Windows PowerShell in the repository root**, stage the new revision in a fresh VM directory and carry over the existing `.env`:

```powershell
$rev = git rev-parse --short HEAD
$key = "$HOME/.ssh/paylink_vm"
$old = 'paylink-2b9f00b.9bePfI'                     # current deployment directory on the VM
ssh -i $key birdbox 'echo reachable'                # stop here if this times out
$bundle = Join-Path $env:TEMP "paylink-$rev.tar.gz"
git archive --format=tar.gz -o $bundle HEAD
$dir = (ssh -i $key birdbox "mktemp -d `$HOME/paylink-$rev.XXXXXX").Trim()
if (-not $dir) { throw 'SSH to the VM failed; check the key, host and network.' }
scp -i $key $bundle "birdbox:$dir/source.tar.gz"
ssh -i $key birdbox "cd $dir && tar -xzf source.tar.gz && rm source.tar.gz && cp ~/$old/.env . && chmod 600 .env && docker compose -p paylink-smoke config --quiet && echo $dir"
```

The last line prints the new directory. No `sudo` is needed for this step.

**2. In the VM terminal**, rebuild and restart the stack. `sudo` asks for your password there:

```sh
cd NEW_DIRECTORY_PRINTED_ABOVE
sudo docker compose -p paylink-smoke up --build -d
sudo docker compose -p paylink-smoke ps
curl -fsS http://127.0.0.1:8080/health
```

**3. Verify from Windows** through the tunnel from [step 3 above](#resume-the-existing-windows--vm-setup), then delete the previous directory once the new one is confirmed: `rm -rf ~/paylink-2b9f00b.9bePfI`. For the next redeploy, set `$old` to the directory that is now live.

### Why the project name matters

`-p paylink-smoke` selects the existing stack and therefore the existing volume `paylink-smoke_pgdata`. Without it, Compose uses `name: paylink` from `compose.yaml` and creates a **new, empty** volume — the API starts, but every table and row is missing, which looks like data loss. Keep the same `-p` name, the same `.env` and the same volume for the whole life of a deployment.

The database applies `infra/postgres/01-api-role.sql` only when it initializes an **empty** volume, so a redeploy reuses the existing database logins. Do not regenerate `.env` to force a password change; that requires an explicit database change instead. A docs-only commit needs no redeploy.

### Rollback and generic hosts

The previous directory stays intact, so rolling back means running `sudo docker compose -p paylink-smoke up --build -d` there again. Once a release adds database migrations, roll the code back only together with a compatible schema.

For any other host, the shape is the same: commit, `git archive`, copy to a **fresh** directory, reuse that deployment's `.env`, then `docker compose -p NAME up --build -d` from the new directory and repeat the endpoint checks. Unpacking into a fresh directory avoids keeping files you deleted. In a Git checkout on the host, pull the reviewed revision and rebuild in place instead.

## Verification record

On **21 November 2026**, commit `2b9f00b` was copied from a Git archive to a fresh Linux VM directory. The operator started `paylink-smoke` with `sudo docker compose`; checks over SSH returned:

| Probe | Observed |
|---|---|
| `/health/live`, `/health/ready`, `/health` | All HTTP 200 with `Healthy`; the readiness check used the API's PostgreSQL login. |
| `/api/system/info` | HTTP 200; service `PayLink API`, phase `Phase 1 foundation`. |
| `/openapi/v1.json` | HTTP 200; OpenAPI 3.1.1 with `GET /api/system/info`. |

The [hosted CI run for that revision](https://github.com/birdbox219/PayLink/actions/runs/44899578360) also passed `build-lint-test` and `docker-verify`. These results establish startup and connectivity for this revision; they do not establish data persistence after a restart or acceptance of future migrations and biller mocks.

### Phase 2 biller deployment

On **10 December 2026**, the team deployed biller commit `56f9277` to the existing `paylink-smoke` project on the Linux VM. The API and three mock images built. The schema owner applied `InitialBillerCatalog` and `BillerCallbackInbox`; the lower-privilege `paylink_api` login could read three seeded billers, three services, and the empty callback inbox.

The API liveness, readiness, and system-info checks passed; ElectroCo, AquaCo, and TopUpNet health checks returned HTTP 200 on ports 5001–5003. The deployed OpenAPI document exposed `/api/admin/billers` and `/api/webhooks/{billerCode}`. A separate read-only SSH check confirmed all four HTTP health responses and the OpenAPI routes. This verifies the biller deployment and schema access; it does not establish end-to-end payment settlement, automated deployment from `main`, or rollback.
