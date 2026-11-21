# Run PayLink on a remote Docker host

**Workstation:** edit the code, use Git, and open the browser. **Docker host:** build the image, run Compose, and store `.env` and the database volume. Your workstation needs an SSH client for this workflow, not Docker or the .NET SDK. If Docker is local, use the [README quick start](../README.md#quick-start) instead.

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

### Updating the deployment

In a Git checkout, pull the reviewed revision before rebuilding. For an archive deployment, unpack the new archive in a fresh directory to avoid retaining deleted files, and securely reuse the existing host `.env` and the **same Compose project name** if this is an update to the same stack. Then run `docker compose up --build -d` for that project and repeat the endpoint checks. A GitHub push runs CI; it does not update the VM.

## Verification record

On **21 November 2026**, commit `2b9f00b` was copied from a Git archive to a fresh Linux VM directory. The operator started `paylink-smoke` with `sudo docker compose`; checks over SSH returned:

| Probe | Observed |
|---|---|
| `/health/live`, `/health/ready`, `/health` | All HTTP 200 with `Healthy`; the readiness check used the API's PostgreSQL login. |
| `/api/system/info` | HTTP 200; service `PayLink API`, phase `Phase 1 foundation`. |
| `/openapi/v1.json` | HTTP 200; OpenAPI 3.1.1 with `GET /api/system/info`. |

The [hosted CI run for that revision](https://github.com/birdbox219/PayLink/actions/runs/44899578360) also passed `build-lint-test` and `docker-verify`. These results establish startup and connectivity for this revision; they do not establish data persistence after a restart or acceptance of future migrations and biller mocks.
