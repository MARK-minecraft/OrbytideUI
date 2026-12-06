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
      AnythingRuntimeProbe  the engine lifecycle, ports, health and data root
      AnythingClientProbe   the typed AnythingLLM client against a stub transport
      KnowledgeProbe        the document library: hashing, duplicates, preview, job store, gate
      EmbeddingProbe        provider config, DPAPI keys, fingerprints, rebuild plan, diagnostics
      TrajectoryProbe       a turn's steps on disk: truncation, dedupe, 60-turn cap, cancel/error
      DshEngineProbe        the DeepSeek Harness bridge: NDJSON mapping, child lifecycle, cancel
      KnowledgeE2E          the real engine: import, embed, search, duplicates, deletion

    The last one starts node and needs an embedding model. It reports SKIP (exit 0) when the
    engine is not prepared or the model host is unreachable, so the default run stays usable
    offline; on a blocked network set ORBYTIDE_EMBEDDING_MODEL_HOST to a mirror.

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

# 探针把结果写进管道时用的是 UTF-8；PowerShell 5.1 默认按控制台代码页（这里是 GBK）解码，
# 中文断言就会变成乱码。英文断言不受影响，所以统一按 UTF-8 解码是安全的那一侧。
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

# The IDE bundle and the embedding model live in one shared folder (see prototype/ResourceRoot.cs).
# Pointing the run at it is what makes the real E2E start without downloading 23 MB every time.
$sharedResources = Join-Path $desktop 'resources'
if ((Test-Path $sharedResources) -and -not $env:ORBYTIDE_RESOURCE_ROOT) {
    $env:ORBYTIDE_RESOURCE_ROOT = $sharedResources
}

# EmbeddingProbe would otherwise write under %TEMP%, which is denied for processes started by
# automation (and for some restricted-token launches). Each run still gets its own leaf folder
# inside this root, so a leftover from an earlier run cannot change a result.
if (-not $env:ORDER07_PROBE_ROOT) {
    $env:ORDER07_PROBE_ROOT = Join-Path $tools 'EmbeddingProbe\probe-root'
}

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
    @{ Name = 'KnowledgeProbe'; Kind = 'dotnet'; Dir = 'KnowledgeProbe'; Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'EmbeddingProbe'; Kind = 'dotnet'; Dir = 'EmbeddingProbe'; Args = @('run', '--nologo', '-v', 'q') }
    @{ Name = 'TrajectoryProbe'; Kind = 'dotnet'; Dir = 'TrajectoryProbe'; Args = @('run', '--nologo', '-v', 'q') }
    # DeepSeek Harness 桥：解析线上格式 + 真的起一个子进程（stub，或者 ORBYTIDE_DSH_REAL 指的真运行时）。
    @{ Name = 'DshEngineProbe'; Kind = 'dotnet'; Dir = 'DshEngineProbe'; Args = @('run', '--nologo', '-v', 'q') }
    # The only test that starts the real engine and imports real files. It reports SKIP and
    # exits 0 when the vendored engine has not been prepared or when no embedding model can be
    # reached, so it is safe in the default run; set ORBYTIDE_EMBEDDING_MODEL_HOST to a mirror
    # (for example https://hf-mirror.com) on a network where the Hugging Face hub is blocked.
    @{ Name = 'KnowledgeE2E'; Kind = 'dotnet'; Dir = 'KnowledgeE2E'; Args = @('run', '--nologo', '-v', 'q') }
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
