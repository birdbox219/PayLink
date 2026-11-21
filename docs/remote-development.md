# Optional: edit locally, run Docker elsewhere

Use this when Docker runs on a different machine from your editor. Your workstation does not need Docker or the .NET SDK. Put the checkout and its build inputs on the Docker host: Compose mounts `infra/postgres/01-api-role.sql` from that host's filesystem.

Use your team's usual clone, sync or shared folder. If the repo is local-only, the following is one example for a **PowerShell workstation and a Linux SSH host**. Substitute your own account and address; no specific VM, SSH alias or shared folder is required.

```powershell
# From the local repository root:
$remote = 'YOUR_USER@YOUR_HOST'
$bundle = Join-Path $env:TEMP 'paylink-foundation.tar.gz'
tar.exe -czf $bundle --exclude=bin --exclude=obj Dockerfile .dockerignore compose.yaml .env.example PayLink.slnx src infra
scp $bundle "${remote}:paylink-foundation.tar.gz"
ssh $remote 'mkdir -p ~/paylink && tar -xzf ~/paylink-foundation.tar.gz -C ~/paylink'
```

Run the [quick start](../README.md#quick-start) in `~/paylink` on the remote host. Create `.env` there; the example archive excludes it. After editing locally, sync the updated sources and rebuild on the host.

To reach the loopback-only API from your workstation, keep an SSH tunnel open:

```sh
ssh -N -L 8080:127.0.0.1:8080 YOUR_USER@YOUR_HOST
```

Open `http://127.0.0.1:8080/health` **on your workstation**. If local port 8080 is busy, change only the first `8080` in the tunnel command and use that port in your browser.
