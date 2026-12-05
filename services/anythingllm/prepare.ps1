# prepare.ps1 - install the runtime dependencies of the vendored AnythingLLM engine.
#
# Installs server/ and collector/ from the committed yarn.lock with the frozen mode,
# generates the Prisma client, and records what was installed. It never touches
# frontend/, never runs "yarn setup", and never writes outside this folder.
#
# Usage:
#   .\prepare.ps1              production dependencies only
#   .\prepare.ps1 -WithDev     also install devDependencies (needed for lint)
#   .\prepare.ps1 -SkipInstall reuse an existing node_modules, only regenerate Prisma
#   .\prepare.ps1 -Clean       remove node_modules first
#   .\prepare.ps1 -Offline     install only from the existing Yarn cache
#
# Exit code: 0 on success, non-zero on any failure.

[CmdletBinding()]
param(
    [switch]$WithDev,
    [switch]$SkipInstall,
    [switch]$Clean,
    [switch]$Offline,
    [string]$Registry = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$server = Join-Path $root "server"
$collector = Join-Path $root "collector"
$buildDir = Join-Path $root ".build"

function Fail([string]$message) {
    Write-Host "prepare: FAILED - $message" -ForegroundColor Red
    exit 1
}

function Invoke-Step([string]$label, [scriptblock]$action) {
    Write-Host ""
    Write-Host "== $label" -ForegroundColor Cyan
    & $action
    if ($LASTEXITCODE -ne 0) {
        Fail "$label exited with code $LASTEXITCODE"
    }
}

# --- node ------------------------------------------------------------------
$node = Get-Command node -ErrorAction SilentlyContinue
if (-not $node) { Fail "node.exe was not found on PATH (need >= 18.12.1)" }
$nodeVersion = (& node --version).Trim()
if ($nodeVersion -notmatch '^v(\d+)\.(\d+)\.(\d+)') { Fail "cannot parse node version: $nodeVersion" }
$major = [int]$Matches[1]
$minor = [int]$Matches[2]
if ($major -lt 18 -or ($major -eq 18 -and $minor -lt 12)) {
    Fail "node $nodeVersion is too old; AnythingLLM requires >= 18.12.1"
}
Write-Host "node   $nodeVersion"

# --- yarn ------------------------------------------------------------------
$yarnExe = $null
$yarnArgs = @()
$yarnLabel = $null
if (Get-Command yarn -ErrorAction SilentlyContinue) {
    $yarnExe = "yarn"
    $yarnLabel = (& yarn --version).Trim()
} elseif (Get-Command corepack -ErrorAction SilentlyContinue) {
    $yarnExe = "corepack"
    $yarnArgs = @("yarn")
    $yarnLabel = (& corepack yarn --version).Trim()
} else {
    $yarnExe = "npx"
    $yarnArgs = @("--yes", "yarn@1.22.22")
    $yarnLabel = "1.22.22 (via npx)"
}
Write-Host "yarn   $yarnLabel"

function Invoke-Yarn([string]$workingDirectory, [string[]]$arguments) {
    Push-Location $workingDirectory
    try {
        $all = @()
        $all += $yarnArgs
        $all += $arguments
        & $yarnExe @all
    } finally {
        Pop-Location
    }
}

# --- install ---------------------------------------------------------------
if ($Clean) {
    foreach ($dir in @($server, $collector)) {
        $modules = Join-Path $dir "node_modules"
        if (Test-Path $modules) {
            Write-Host "removing $modules"
            Remove-Item -LiteralPath $modules -Recurse -Force
        }
    }
}

if (-not $SkipInstall) {
    # Native runtime packages ship prebuilt binaries. Install hooks are neither needed nor
    # permitted by some desktop sandboxes; Prisma generate is run explicitly below.
    $installArgs = @("install", "--frozen-lockfile", "--non-interactive", "--ignore-scripts", "--network-timeout", "600000")
    if (-not $WithDev) { $installArgs += "--production=true" }
    if ($Offline) { $installArgs += "--offline" }
    if ($Registry) { $installArgs += "--registry"; $installArgs += $Registry }

    # The desktop host supplies no bundled Chromium. Link scraping is configured in phase 06;
    # downloading a browser during dependency installation would be large and non-reproducible.
    $env:PUPPETEER_SKIP_DOWNLOAD = "true"

    Invoke-Step "install server dependencies" { Invoke-Yarn $server $installArgs }
    Invoke-Step "install collector dependencies" { Invoke-Yarn $collector $installArgs }
}

# --- prisma ----------------------------------------------------------------
if ($Registry -like "*npmmirror.com*") {
    # Prisma fetches its query engine from its own host; the mirror keeps the same layout.
    $env:PRISMA_ENGINES_MIRROR = "https://registry.npmmirror.com/-/binary/prisma"
}
Invoke-Step "generate prisma client" {
    Push-Location $server
    try {
        # prisma 5.3.1 is a regular dependency, so the production install already has the CLI.
        & node "node_modules/prisma/build/index.js" generate --schema "prisma/schema.prisma"
    } finally {
        Pop-Location
    }
}

# --- record ----------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
$serverLock = (Get-FileHash (Join-Path $server "yarn.lock") -Algorithm SHA256).Hash
$collectorLock = (Get-FileHash (Join-Path $collector "yarn.lock") -Algorithm SHA256).Hash
$marker = [ordered]@{
    node = $nodeVersion
    yarn = $yarnLabel
    withDev = [bool]$WithDev
    offline = [bool]$Offline
    registry = $Registry
    serverLock = $serverLock
    collectorLock = $collectorLock
    preparedAt = (Get-Date).ToString("o")
}
$marker | ConvertTo-Json | Set-Content -Path (Join-Path $buildDir "prepared.json") -Encoding UTF8

Write-Host ""
Write-Host "prepare: OK - $(Join-Path $buildDir 'prepared.json')" -ForegroundColor Green
exit 0
