# smoke-headless.ps1 - start the vendored AnythingLLM engine once and prove it answers.
#
# What it does:
#   1. applies Prisma migrations (creates server/storage/anythingllm.db if missing)
#   2. starts collector + server on free loopback ports with a temporary STORAGE_DIR
#   3. checks /api/ping, the collector /accepts, loopback-only binding,
#      HEADLESS (no "/" page) and DISABLE_SWAGGER_DOCS (no /api/docs)
#   4. stops both processes and removes the temporary storage
#
# It does not install dependencies: run services/anythingllm/prepare.ps1 first.
#
# Usage: .\smoke-headless.ps1 [-TimeoutSeconds 90]
# Exit code: 0 when every check passes, non-zero otherwise.

[CmdletBinding()]
param(
    [int]$TimeoutSeconds = 90
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$serviceRoot = Join-Path (Split-Path -Parent $scriptDir) "services\anythingllm"
$serverDir = Join-Path $serviceRoot "server"
$collectorDir = Join-Path $serviceRoot "collector"

$failures = New-Object System.Collections.Generic.List[string]
function Check([string]$label, [bool]$condition, [string]$detail = "") {
    if ($condition) {
        Write-Host "  PASS  $label"
    } else {
        Write-Host "  FAIL  $label  $detail" -ForegroundColor Red
        $failures.Add($label) | Out-Null
    }
}

function Get-FreePort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    return $port
}

function Wait-Http([string]$url, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5
            if ($response.StatusCode -eq 200) { return $response }
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }
    return $null
}

if (-not (Test-Path (Join-Path $serverDir "node_modules"))) {
    Write-Host "smoke: server dependencies are missing; run services\anythingllm\prepare.ps1 first" -ForegroundColor Red
    exit 2
}
if (-not (Test-Path (Join-Path $collectorDir "node_modules"))) {
    Write-Host "smoke: collector dependencies are missing; run services\anythingllm\prepare.ps1 first" -ForegroundColor Red
    exit 2
}

$serverPort = Get-FreePort
$collectorPort = Get-FreePort
$tempStorage = Join-Path ([System.IO.Path]::GetTempPath()) ("orbytide-smoke-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempStorage | Out-Null

$dbPath = Join-Path $serverDir "storage\anythingllm.db"
$dbExisted = Test-Path $dbPath
# The engine writes server\.env on first boot (SIG_KEY, SIG_SALT, ports, STORAGE_DIR).
# A leftover file would be picked up by the next run, so remove it when we created it.
$envPath = Join-Path $serverDir ".env"
$envExisted = Test-Path $envPath
$serverOut = Join-Path $tempStorage "server.out.log"
$serverErr = Join-Path $tempStorage "server.err.log"
$collectorOut = Join-Path $tempStorage "collector.out.log"
$collectorErr = Join-Path $tempStorage "collector.err.log"

# Children inherit the current process environment.
$saved = @{}
foreach ($name in @("SERVER_PORT", "COLLECTOR_PORT", "SERVER_HOST", "COLLECTOR_HOST", "HEADLESS",
                    "DISABLE_TELEMETRY", "DISABLE_SWAGGER_DOCS", "STORAGE_DIR", "NODE_ENV")) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}

$server = $null
$collector = $null

# Two things to normalise before spawning children:
#  1. This shell can carry both HTTPS_PROXY and https_proxy. Start-Process builds a
#     dictionary keyed by name and throws "Item has already been added" on the pair.
#  2. The engine must not reach the network during a smoke run, and the proxy port is
#     not guaranteed to be listening.
# So drop every proxy variable (any casing) and restore the values afterwards.
$droppedEnv = @{}
foreach ($key in @([System.Environment]::GetEnvironmentVariables().Keys)) {
    $name = $key.ToString()
    if ($name -notmatch '^(https?|all|no)_proxy$') { continue }
    $droppedEnv[$name] = [System.Environment]::GetEnvironmentVariable($name)
    [System.Environment]::SetEnvironmentVariable($name, $null)
    Write-Host "  note  cleared proxy env var $name"
}

try {
    $env:SERVER_PORT = "$serverPort"
    $env:COLLECTOR_PORT = "$collectorPort"
    $env:SERVER_HOST = "127.0.0.1"
    $env:COLLECTOR_HOST = "127.0.0.1"
    $env:HEADLESS = "true"
    $env:DISABLE_TELEMETRY = "true"
    $env:DISABLE_SWAGGER_DOCS = "true"
    $env:STORAGE_DIR = $tempStorage
    $env:NODE_ENV = "production"

    Write-Host "== prisma migrate deploy" -ForegroundColor Cyan
    Push-Location $serverDir
    try {
        & node "node_modules/prisma/build/index.js" migrate deploy --schema "prisma/schema.prisma"
        if ($LASTEXITCODE -ne 0) { throw "prisma migrate deploy returned $LASTEXITCODE" }
        & node "node_modules/prisma/build/index.js" db seed
        if ($LASTEXITCODE -ne 0) { throw "prisma db seed returned $LASTEXITCODE" }
    } finally {
        Pop-Location
    }

    Write-Host "== start collector on $collectorPort" -ForegroundColor Cyan
    $collector = Start-Process -FilePath "node" -ArgumentList "index.js" -WorkingDirectory $collectorDir `
        -RedirectStandardOutput $collectorOut -RedirectStandardError $collectorErr -PassThru -WindowStyle Hidden

    Write-Host "== start server on $serverPort" -ForegroundColor Cyan
    $server = Start-Process -FilePath "node" -ArgumentList "index.js" -WorkingDirectory $serverDir `
        -RedirectStandardOutput $serverOut -RedirectStandardError $serverErr -PassThru -WindowStyle Hidden

    $ping = Wait-Http "http://127.0.0.1:$serverPort/api/ping" $TimeoutSeconds
    $accepts = Wait-Http "http://127.0.0.1:$collectorPort/accepts" ([Math]::Min($TimeoutSeconds, 45))

    Write-Host ""
    Write-Host "== checks" -ForegroundColor Cyan
    Check "server answers /api/ping" ($null -ne $ping) "see $serverErr"
    Check "collector answers /accepts" ($null -ne $accepts) "see $collectorErr"

    if ($ping) {
        $body = $ping.Content | ConvertFrom-Json
        Check "ping reports online=true" ($body.online -eq $true) "body: $($ping.Content)"
    }

    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort @($serverPort, $collectorPort) -ErrorAction SilentlyContinue)
    Check "server and collector are listening" ($listeners.Count -ge 2) "found $($listeners.Count) listeners"
    $notLoopback = @($listeners | Where-Object { $_.LocalAddress -ne "127.0.0.1" })
    Check "both bind 127.0.0.1 only" ($notLoopback.Count -eq 0) "addresses: $($notLoopback.LocalAddress -join ',')"

    $root = $null
    try { $root = Invoke-WebRequest -Uri "http://127.0.0.1:$serverPort/" -UseBasicParsing -TimeoutSec 10 } catch { $root = $_.Exception.Response }
    Check "HEADLESS leaves no index page" ($null -ne $root -and [int]$root.StatusCode -eq 404) "status: $($root.StatusCode)"

    $docs = $null
    try { $docs = Invoke-WebRequest -Uri "http://127.0.0.1:$serverPort/api/docs/" -UseBasicParsing -TimeoutSec 10 } catch { $docs = $_.Exception.Response }
    Check "swagger UI is disabled" ($null -ne $docs -and [int]$docs.StatusCode -eq 404) "status: $($docs.StatusCode)"
} catch {
    Write-Host "smoke: $($_.Exception.Message)" -ForegroundColor Red
    $failures.Add($_.Exception.Message) | Out-Null
} finally {
    foreach ($process in @($server, $collector)) {
        if ($null -ne $process -and -not $process.HasExited) {
            try { & taskkill /PID $process.Id /T /F | Out-Null } catch { }
        }
    }
    foreach ($name in $saved.Keys) {
        [Environment]::SetEnvironmentVariable($name, $saved[$name])
    }
    foreach ($name in $droppedEnv.Keys) {
        [System.Environment]::SetEnvironmentVariable($name, $droppedEnv[$name])
    }
    if (-not $dbExisted -and (Test-Path $dbPath)) {
        Remove-Item -LiteralPath $dbPath -Force -ErrorAction SilentlyContinue
    }
    if (-not $envExisted -and (Test-Path $envPath)) {
        Remove-Item -LiteralPath $envPath -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $tempStorage -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
if ($failures.Count -eq 0) {
    Write-Host "smoke: PASS" -ForegroundColor Green
    exit 0
}
Write-Host "smoke: FAIL ($($failures.Count))" -ForegroundColor Red
exit 1
