#Requires -Version 5.1
<#
.SYNOPSIS
Deploys the current Git commit of PayLink to a remote Docker host over SSH.

.DESCRIPTION
Packages HEAD with `git archive`, copies it to a fresh directory on the Docker
host, reuses that deployment's existing .env, rebuilds the Compose stack and
checks the health endpoints. Settings come from .paylink.env at the repository
root; copy .paylink.env.example once and edit the host, key and project name.

The stack is started through `ssh -t`, so `sudo` can prompt for the password in
your terminal. Nothing else needs sudo.

.PARAMETER Push
Runs `git push origin HEAD` before deploying.

.PARAMETER Prune
Deletes older paylink-<revision>.* directories on the host after a successful
deploy, keeping only the one that is now live.

.PARAMETER NoVerify
Skips the HTTP endpoint checks.

.PARAMETER Force
Deploys even when the working tree has uncommitted changes. Those changes are
not sent: `git archive` ships committed files only.
#>
[CmdletBinding()]
param(
    [switch]$Push,
    [switch]$Prune,
    [switch]$NoVerify,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$configPath = Join-Path $repoRoot '.paylink.env'

function Write-Step([string]$Text) {
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Get-Setting([hashtable]$Config, [string]$Name, [string]$Default) {
    if ($Config.ContainsKey($Name) -and $Config[$Name]) { return $Config[$Name] }
    return $Default
}

# --- settings -------------------------------------------------------------

if (-not (Test-Path -LiteralPath $configPath)) {
    throw "Missing $configPath. Copy .paylink.env.example to .paylink.env and set the host, key and Compose project."
}

$config = @{}
foreach ($line in Get-Content -LiteralPath $configPath) {
    $trimmed = $line.Trim()
    if (-not $trimmed -or $trimmed.StartsWith('#')) { continue }
    $parts = $trimmed -split '=', 2
    if ($parts.Count -ne 2) { continue }
    $config[$parts[0].Trim()] = $parts[1].Trim()
}

$sshHost = Get-Setting $config 'PAYLINK_SSH_HOST' ''
$keyPath = Get-Setting $config 'PAYLINK_SSH_KEY' ''
$project = Get-Setting $config 'PAYLINK_COMPOSE_PROJECT' 'paylink'
$remotePort = Get-Setting $config 'PAYLINK_REMOTE_PORT' '8080'

if (-not $sshHost) { throw 'Set PAYLINK_SSH_HOST in .paylink.env (for example birdbox or user@host).' }
if ($keyPath -match '^~[\\/]') { $keyPath = Join-Path $HOME $keyPath.Substring(2) }

$sshArgs = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '-o', 'StrictHostKeyChecking=accept-new')
if ($keyPath) { $sshArgs += @('-i', $keyPath) }

Push-Location $repoRoot
$bundle = $null
try {
    # --- preflight --------------------------------------------------------

    if ($Push) {
        Write-Step "Pushing $(git rev-parse --short HEAD) to origin"
        & git push origin HEAD
        if ($LASTEXITCODE -ne 0) { throw 'git push failed.' }
    }

    $dirty = @(& git status --porcelain)
    if ($dirty.Count -gt 0) {
        if (-not $Force) {
            $dirty | ForEach-Object { Write-Host "    $_" }
            throw 'Commit or stash these changes first: a deployment sends committed files only. Use -Force to deploy HEAD anyway.'
        }
        Write-Warning 'Uncommitted changes are present and will not be deployed.'
    }

    $rev = (& git rev-parse --short HEAD).Trim()
    Write-Step "Checking SSH access to $sshHost"
    $probe = & ssh @sshArgs $sshHost 'echo reachable' 2>&1
    if ($LASTEXITCODE -ne 0 -or $probe -notcontains 'reachable') {
        throw "Cannot reach $sshHost over SSH. Start the Docker host and check PAYLINK_SSH_HOST/PAYLINK_SSH_KEY. Details: $probe"
    }

    # --- package and copy -------------------------------------------------

    $bundle = Join-Path ([IO.Path]::GetTempPath()) "paylink-$rev-$([guid]::NewGuid().ToString('N').Substring(0, 6)).tar.gz"
    Write-Step "Packaging $rev"
    & git archive --format=tar.gz -o $bundle HEAD
    if ($LASTEXITCODE -ne 0) { throw 'git archive failed.' }

    $newDir = (& ssh @sshArgs $sshHost "mktemp -d `$HOME/paylink-$rev.XXXXXX" | Select-Object -Last 1)
    if ($LASTEXITCODE -ne 0 -or -not $newDir -or $newDir.Trim() -notmatch '^/') {
        throw 'Could not create a release directory on the Docker host.'
    }
    $newDir = $newDir.Trim()

    Write-Step "Copying to $newDir"
    & scp @sshArgs $bundle "${sshHost}:$newDir/source.tar.gz"
    if ($LASTEXITCODE -ne 0) { throw 'scp failed.' }

    # --- reuse the existing deployment's .env -----------------------------

    $findOld = @'
for d in $(ls -dt $HOME/paylink-*/ 2>/dev/null); do
  d=${d%/}
  if [ "$d" != "__NEW__" ] && [ -f "$d/.env" ] && [ -f "$d/compose.yaml" ]; then
    printf '%s' "$d"
    break
  fi
done
'@
    $findOld = $findOld.Replace('__NEW__', $newDir)
    $oldDir = (& ssh @sshArgs $sshHost $findOld | Select-Object -Last 1)
    if ($oldDir) { $oldDir = $oldDir.Trim() }

    if ($oldDir) {
        Write-Step "Reusing .env from $oldDir"
    }
    else {
        Write-Step 'No previous deployment found; generating .env on the host'
    }

    $prepare = @'
set -eu
cd "__NEW__"
tar -xzf source.tar.gz
rm source.tar.gz
if [ -n "__OLD__" ] && [ -f "__OLD__/.env" ]; then
  cp "__OLD__/.env" .env
else
  umask 077
  printf 'POSTGRES_PASSWORD=%s\nPAYLINK_API_PASSWORD=%s\n' \
    "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env
fi
chmod 600 .env
docker compose -p __PROJECT__ config --quiet
'@
    $prepare = $prepare.Replace('__NEW__', $newDir).Replace('__OLD__', [string]$oldDir).Replace('__PROJECT__', $project)

    & ssh @sshArgs $sshHost $prepare
    if ($LASTEXITCODE -ne 0) { throw 'Preparing the release directory failed.' }

    # --- build and start --------------------------------------------------

    $composeCommand = "cd '$newDir' && sudo docker compose -p '$project' up --build -d"
    $resumeArgs = @('-t')
    if ($keyPath) { $resumeArgs += @('-i', $keyPath) }
    $resumeArgs += $sshHost
    $resume = (@('ssh') + $resumeArgs + "`"$composeCommand`"") -join ' '

    if ([Console]::IsInputRedirected) {
        Write-Warning 'This shell cannot type the sudo password, so nothing was started. The release is staged and ready.'
        Write-Host 'Run this in your own terminal, then repeat the deploy or run scripts/tunnel.ps1 -Status:'
        Write-Host "    $resume" -ForegroundColor Yellow
        throw "Stopped before starting containers: $resume"
    }

    Write-Step "Building and starting project '$project' (enter the sudo password if asked)"
    & ssh -t @sshArgs $sshHost $composeCommand
    if ($LASTEXITCODE -ne 0) {
        throw "docker compose failed on the Docker host. Retry in your own terminal: $resume"
    }

    # --- verify -----------------------------------------------------------

    if (-not $NoVerify) {
        Write-Step 'Checking endpoints on the Docker host'
        $verify = @'
base=http://127.0.0.1:__PORT__
for i in $(seq 1 30); do
  if curl -fsS --max-time 5 "$base/health" >/dev/null 2>&1; then break; fi
  sleep 2
done
status=0
check() {
  code=$(curl -s -o /tmp/paylink-probe -w '%{http_code}' --max-time 5 "$base$1" || echo 000)
  printf '    %-20s HTTP %s\n' "$1" "$code"
  [ "$code" = 200 ] || status=1
}
check /health/live
check /health/ready
check /api/system/info
check /openapi/v1.json
rm -f /tmp/paylink-probe
exit $status
'@
        $verify = $verify.Replace('__PORT__', $remotePort)
        & ssh @sshArgs $sshHost $verify
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "One or more endpoint checks failed. Inspect: ssh $sshHost 'cd $newDir && docker compose -p $project logs --tail=100'"
        }
    }

    # --- prune ------------------------------------------------------------

    if ($Prune -and $oldDir) {
        Write-Step 'Removing previous release directories'
        $prune = @'
for d in $HOME/paylink-*; do
  [ -d "$d" ] || continue
  [ "$d" = "__NEW__" ] && continue
  case "${d##*/}" in
    paylink-[0-9a-f]*.[A-Za-z0-9]*) rm -rf "$d" ;;
  esac
done
'@
        $prune = $prune.Replace('__NEW__', $newDir)
        & ssh @sshArgs $sshHost $prune
        if ($LASTEXITCODE -ne 0) { Write-Warning 'Pruning old directories failed; remove them manually.' }
    }

    Write-Host ''
    Write-Host "Deployed $rev to $sshHost" -ForegroundColor Green
    Write-Host "    project   $project"
    Write-Host "    directory $newDir"
    Write-Host "    tunnel    scripts/tunnel.ps1   (then open http://127.0.0.1:8080/health)"
    if ($oldDir -and -not $Prune) {
        Write-Host "    previous  $oldDir   (scripts/deploy.ps1 -Prune removes it)"
    }
}
finally {
    if ($bundle -and (Test-Path -LiteralPath $bundle)) {
        Remove-Item -LiteralPath $bundle -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
