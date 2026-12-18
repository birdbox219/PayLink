#Requires -Version 5.1
<#
.SYNOPSIS
Opens, checks or closes the SSH tunnel from this workstation to the PayLink API.

.DESCRIPTION
Forwards local ports to both the web UI (default 3000) and API (default 8080)
on the Docker host, so http://127.0.0.1:3000/ and http://127.0.0.1:8080/health
work in your browser while the containers stay remote. Settings come from
.paylink.env at the repository root.

.PARAMETER Stop
Closes the tunnel opened by this script.

.PARAMETER Status
Reports whether the tunnel is running and whether the API and Web UI answer.

.PARAMETER LocalPort
Local API port to open. Defaults to PAYLINK_LOCAL_PORT in .paylink.env, else 8080.

.PARAMETER WebPort
Local Web UI port to open. Defaults to PAYLINK_WEB_PORT in .paylink.env, else 3000.
#>
[CmdletBinding()]
param(
    [switch]$Stop,
    [switch]$Status,
    [int]$LocalPort = 0,
    [int]$WebPort = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$configPath = Join-Path $repoRoot '.paylink.env'

if (-not (Test-Path -LiteralPath $configPath)) {
    throw "Missing $configPath. Copy .paylink.env.example to .paylink.env and set the host and key."
}

$config = @{}
foreach ($line in Get-Content -LiteralPath $configPath) {
    $trimmed = $line.Trim()
    if (-not $trimmed -or $trimmed.StartsWith('#')) { continue }
    $parts = $trimmed -split '=', 2
    if ($parts.Count -ne 2) { continue }
    $config[$parts[0].Trim()] = $parts[1].Trim()
}

function Get-Setting([string]$Name, [string]$Default) {
    if ($config.ContainsKey($Name) -and $config[$Name]) { return $config[$Name] }
    return $Default
}

$sshHost = Get-Setting 'PAYLINK_SSH_HOST' ''
$keyPath = Get-Setting 'PAYLINK_SSH_KEY' ''
if (-not $LocalPort) { $LocalPort = [int](Get-Setting 'PAYLINK_LOCAL_PORT' '8080') }
$remotePort = Get-Setting 'PAYLINK_REMOTE_PORT' '8080'
if (-not $WebPort) { $WebPort = [int](Get-Setting 'PAYLINK_WEB_PORT' '3000') }
$remoteWebPort = Get-Setting 'PAYLINK_REMOTE_WEB_PORT' '3000'

if (-not $sshHost) { throw 'Set PAYLINK_SSH_HOST in .paylink.env.' }
if ($keyPath -match '^~[\\/]') { $keyPath = Join-Path $HOME $keyPath.Substring(2) }

$pidFile = Join-Path ([IO.Path]::GetTempPath()) "paylink-tunnel-$LocalPort.pid"
$url = "http://127.0.0.1:$LocalPort/health"
$webUrl = "http://127.0.0.1:$WebPort/"

function Get-TunnelProcess {
    if (-not (Test-Path -LiteralPath $pidFile)) { return $null }
    $saved = (Get-Content -LiteralPath $pidFile -First 1).Trim()
    if (-not $saved) { return $null }
    return Get-Process -Id ([int]$saved) -ErrorAction SilentlyContinue
}

function Test-Endpoint([string]$TargetUrl) {
    try {
        $response = Invoke-WebRequest -Uri $TargetUrl -TimeoutSec 5 -UseBasicParsing
        return "HTTP $($response.StatusCode)"
    }
    catch {
        return "no response ($($_.Exception.Message))"
    }
}

if ($Stop) {
    $process = Get-TunnelProcess
    if ($process) {
        Stop-Process -Id $process.Id -Force
        Write-Host "Closed tunnel on ports $WebPort and $LocalPort." -ForegroundColor Green
    }
    else {
        Write-Host "No tunnel recorded for port $LocalPort."
    }
    Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    return
}

if ($Status) {
    $process = Get-TunnelProcess
    if ($process) { Write-Host "Tunnel process $($process.Id) is running for $sshHost." }
    else { Write-Host "No tunnel recorded for port $LocalPort." }
    Write-Host "    Web UI  -> $webUrl ($(Test-Endpoint $webUrl))"
    Write-Host "    API     -> $url ($(Test-Endpoint $url))"
    return
}

# --- start ----------------------------------------------------------------

$existing = Get-TunnelProcess
if ($existing) {
    Write-Host "Tunnel already running (process $($existing.Id)):"
    Write-Host "    Web UI  -> $webUrl ($(Test-Endpoint $webUrl))"
    Write-Host "    API     -> $url ($(Test-Endpoint $url))"
    return
}

$sshArgs = @(
    '-N',
    '-o', 'BatchMode=yes',
    '-o', 'ExitOnForwardFailure=yes',
    '-o', 'ServerAliveInterval=30',
    '-L', "${LocalPort}:127.0.0.1:${remotePort}",
    '-L', "${WebPort}:127.0.0.1:${remoteWebPort}"
)
if ($keyPath) { $sshArgs += @('-i', $keyPath) }
$sshArgs += $sshHost

$process = Start-Process -FilePath 'ssh' -ArgumentList $sshArgs -PassThru -WindowStyle Hidden
Set-Content -LiteralPath $pidFile -Value $process.Id -Encoding ascii

for ($attempt = 0; $attempt -lt 10; $attempt++) {
    Start-Sleep -Seconds 1
    if ($process.HasExited) { break }
    try {
        $response = Invoke-WebRequest -Uri $url -TimeoutSec 3 -UseBasicParsing
        Write-Host "Tunnel open ($($response.StatusCode)):" -ForegroundColor Green
        Write-Host "    Web UI   $webUrl"
        Write-Host "    Swagger  http://127.0.0.1:$LocalPort/swagger/index.html"
        Write-Host "    Health   $url"
        Write-Host "    Stop     scripts/tunnel.ps1 -Stop"
        return
    }
    catch { }
}

if ($process.HasExited) {
    Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    throw "ssh exited while opening the tunnel. Check that $sshHost is reachable and that port $remotePort is listening on the host."
}

Write-Warning "Tunnel process started, but $url did not answer yet. Run scripts/tunnel.ps1 -Status in a moment."
