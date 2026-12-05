<#
.SYNOPSIS
    Runs every probe in this folder and reports one summary.

.DESCRIPTION
    Seven checks, each self-contained:
      IpcGen         the generated contract files match Ipc/Contracts.cs
      IpcProbe       every Send / router case / page handler agrees with the contract
      AgentTools     tool permissions, context assembly, token budget, request ledger
      SessionProbe   session index, search, rename, archive, delete, legacy migration
      LogProbe       one log folder, seven-day rotation, crash co-location, legacy migration
      ProxyProbe     optional proxy extension detected from the binary, not from source files
      WebProbe       the page under jsdom: escaping, rendering, session list, IPC contract

    Exit code is 0 only when all of them pass, so this can be the CI entry point.

.EXAMPLE
    ./run-tests.ps1
    ./run-tests.ps1 -Only IpcProbe,WebProbe
    ./run-tests.ps1 -Quiet          # summary table only
#>
[CmdletBinding()]
param(
    [string[]] $Only,
    [switch] $Quiet
)

$ErrorActionPreference = 'Stop'
$tools = $PSScriptRoot
$desktop = Split-Path -Parent $tools

$steps = @(
    @{ Name = 'IpcGen';   Kind = 'dotnet'; Dir = 'IpcGen';         Args = @('run', '--nologo', '-v', 'q', '--', '--check') }
    @{ Name = 'IpcProbe'; Kind = 'dotnet'; Dir = 'IpcProbe';       Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'AgentTools'; Kind = 'dotnet'; Dir = 'AgentToolsProbe'; Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'SessionProbe'; Kind = 'dotnet'; Dir = 'SessionProbe'; Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'LogProbe'; Kind = 'dotnet'; Dir = 'LogProbe';       Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'ProxyProbe'; Kind = 'dotnet'; Dir = 'ProxyProbe';   Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'WebProbe'; Kind = 'node';   Dir = 'WebProbe';       Args = @('probe.mjs') }
    @{ Name = 'AnythingRuntimeProbe'; Kind = 'dotnet'; Dir = 'AnythingRuntimeProbe'; Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'AnythingClientProbe'; Kind = 'dotnet'; Dir = 'AnythingClientProbe'; Args = @('run', '--nologo', '-v', 'q') }
)

if ($Only) {
    $steps = $steps | Where-Object { $Only -contains $_.Name }
}

$results = @()
$started = Get-Date

foreach ($step in $steps) {
    $dir = Join-Path $tools $step.Dir
    if (-not (Test-Path $dir)) {
        $results += [pscustomobject]@{ Step = $step.Name; Passed = 0; Failed = 0; Seconds = 0; Status = 'missing' }
        continue
    }

    if (-not $Quiet) { Write-Host "`n=== $($step.Name) ===" -ForegroundColor Cyan }

    Push-Location $dir
    try {
        $clock = Get-Date
        if ($step.Kind -eq 'node') {
            $output = & node @($step.Args) 2>&1 | Out-String
            $code = $LASTEXITCODE
        }
        else {
            $output = & dotnet @($step.Args) 2>&1 | Out-String
            $code = $LASTEXITCODE
        }
        $seconds = [math]::Round(((Get-Date) - $clock).TotalSeconds, 1)
    }
    finally {
        Pop-Location
    }

    if (-not $Quiet) { Write-Host $output.TrimEnd() }

    $passed = ([regex]::Matches($output, '(?m)^\s*PASS\b')).Count
    $failed = ([regex]::Matches($output, '(?m)^\s*FAIL\b')).Count
    $status = if ($code -eq 0) { 'ok' } else { 'FAILED' }
    $results += [pscustomobject]@{
        Step    = $step.Name
        Passed  = $passed
        Failed  = $failed
        Seconds = $seconds
        Status  = $status
    }
}

$totalPassed = ($results | Measure-Object -Property Passed -Sum).Sum
$totalFailed = ($results | Measure-Object -Property Failed -Sum).Sum
$elapsed = [math]::Round(((Get-Date) - $started).TotalSeconds, 1)

if (-not $Quiet) { Write-Host ("`n" + ('-' * 58)) }
$results | Format-Table -AutoSize Step, Passed, Failed, Seconds, Status |
    Out-String -Width 80 |
    Write-Host
Write-Host ""
if ($totalFailed -gt 0 -or ($results | Where-Object { $_.Status -ne 'ok' })) {
    Write-Host "$totalPassed checks passed, $totalFailed failed in ${elapsed}s" -ForegroundColor Red
    exit 1
}

Write-Host "$totalPassed checks passed in ${elapsed}s" -ForegroundColor Green
exit 0
