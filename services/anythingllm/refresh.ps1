# refresh.ps1 - re-vendor server/ and collector/ from a clean AnythingLLM source tree
# and reapply the local patches.
#
# Usage:
#   .\refresh.ps1 -Reference C:\path\to\anything-llm          copy sources only
#   .\refresh.ps1 -Reference C:\path\to\anything-llm -ApplyPatches
#
# The reference tree must be the same upstream version recorded in UPSTREAM.json.
# Nothing here touches the reference tree: it is only read.
#
# Exit code: 0 on success, non-zero on any failure.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Reference,
    [switch]$ApplyPatches
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $root)

function Fail([string]$message) {
    Write-Host "refresh: FAILED - $message" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path (Join-Path $Reference "server\index.js"))) {
    Fail "$Reference does not look like an AnythingLLM tree (server\index.js missing)"
}
if (-not (Test-Path (Join-Path $Reference "collector\index.js"))) {
    Fail "$Reference does not look like an AnythingLLM tree (collector\index.js missing)"
}

# Files that are never part of the headless runtime.
$excludeDirs = @("node_modules", "__tests__", "storage", "public", "hotdir", ".git")
$excludeFiles = @(".env", ".env.local", ".env.production")

function Copy-Tree([string]$source, [string]$destination, [string[]]$extraDirs) {
    $xd = $excludeDirs + $extraDirs
    $args = @($source, $destination, "/MIR", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/R:1", "/W:1", "/XD")
    $args += $xd
    $args += "/XF"
    $args += $excludeFiles
    & robocopy @args | Out-Null
    $code = $LASTEXITCODE
    # robocopy: 0-7 are success codes (including "nothing copied"), 8+ are failures.
    if ($code -ge 8) { Fail "robocopy $source -> $destination returned $code" }
}

Write-Host "== vendor server" -ForegroundColor Cyan
Copy-Tree (Join-Path $Reference "server") (Join-Path $root "server") @()

Write-Host "== vendor collector" -ForegroundColor Cyan
Copy-Tree (Join-Path $Reference "collector") (Join-Path $root "collector") @()

if ($ApplyPatches) {
    Write-Host "== apply patches" -ForegroundColor Cyan
    $patches = Get-ChildItem (Join-Path $root "patches") -Filter "*.patch" | Sort-Object Name
    if (-not $patches) { Fail "no patches found in patches/" }
    foreach ($patch in $patches) {
        Write-Host "   $($patch.Name)"
        & git -C $repoRoot apply --verbose $patch.FullName
        if ($LASTEXITCODE -ne 0) { Fail "git apply failed for $($patch.Name)" }
    }
}

Write-Host ""
Write-Host "refresh: OK" -ForegroundColor Green
Write-Host "Recompute the tree hashes in UPSTREAM.json when the upstream version changes."
exit 0
