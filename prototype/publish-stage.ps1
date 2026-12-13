<#
.SYNOPSIS
    Publishes a deliverable stage folder (publish\<Name>) that runs on its own:
    .NET output + the AnythingLLM engine tree + a bundled node.exe.

.DESCRIPTION
    Stage deliverables used to be cut with an ad-hoc `dotnet publish -o publish\stageNN`.
    That silently drops the two runtime pieces that are not .NET content — the knowledge
    engine (services\anythingllm) and node.exe — which is exactly how a stage build ended
    up with a dead knowledge base ("找不到 Node.js"). This script is now the supported way
    to cut a stage; do not publish stage folders by hand.

    What lands in publish\<Name>:
      1. `dotnet publish` output (includes web\ and singbox\ via csproj Content items)
      2. services\anythingllm (prepared node_modules tree, never its databases/secrets)
      3. node.exe next to the exe — GUI launches inherit no dev PATH, so the engine
         must not depend on whatever the machine has installed
      4. webview2-profile\ (empty; per-user state stays out of the deliverable)

    The script self-checks every one of those before declaring success. -Probe then does
    the real proof: start the published exe with node stripped off PATH and require the
    knowledge engine to come up on the bundled copy (--probe-anything, exit code 0).

USAGE
    powershell -ExecutionPolicy Bypass -File publish-stage.ps1 -Name stage13
    powershell -ExecutionPolicy Bypass -File publish-stage.ps1 -Name stage13 -Probe
    powershell -ExecutionPolicy Bypass -File publish-stage.ps1 -Name stage13 -NoBuild -Probe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$Name,

    [switch]$NoBuild,   # reuse whatever already sits in publish\<Name>; only re-bundle + verify
    [switch]$Probe      # after bundling: strip PATH of node, real-launch, require engine up
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$target = Join-Path (Join-Path $root 'publish') $Name
$project = Join-Path $root 'NativeAssistantPrototype.csproj'
$engineSource = Join-Path (Split-Path -Parent $root) 'services\anythingllm'

$script:checkFailures = 0
function Check([string]$label, [bool]$ok, [string]$detail = '') {
    if ($ok) {
        Write-Host "  PASS  $label"
    } else {
        Write-Host "  FAIL  $label  $detail" -ForegroundColor Red
        $script:checkFailures++
    }
}

# A running copy of the target holds its DLLs open and would fail the publish halfway.
function Stop-TargetInstances([string]$dir) {
    Get-Process -Name 'OrbytideUI' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($dir, 'OrdinalIgnoreCase') } catch { $false }
    } | ForEach-Object {
        Write-Host "  closing the running copy (pid $($_.Id)) first"
        try { $_.CloseMainWindow() | Out-Null } catch { }
    }
    Start-Sleep -Seconds 1
    Get-Process -Name 'OrbytideUI' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($dir, 'OrdinalIgnoreCase') } catch { $false }
    } | ForEach-Object {
        try { Stop-Process -Id $_.Id -Force -ErrorAction Stop } catch { }
        Start-Sleep -Milliseconds 500
    }
}

# ---- 1. .NET publish output --------------------------------------------------------------
if (-not $NoBuild) {
    Stop-TargetInstances $target
    Write-Host "Publishing -> $target"
    & dotnet publish $project -c Release -o $target --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}
if (-not (Test-Path (Join-Path $target 'OrbytideUI.exe'))) {
    throw "No published app in $target (run without -NoBuild first)"
}

# ---- 2. knowledge engine (not a .NET content item) ---------------------------------------
# Prepared by services\anythingllm\prepare.ps1; runtime state never travels with a build.
if (-not (Test-Path (Join-Path $engineSource 'server\package.json'))) {
    throw "The knowledge engine is not prepared: $engineSource (run services\anythingllm\prepare.ps1)"
}
Write-Host 'Bundling the AnythingLLM engine'
$engineTarget = Join-Path $target 'services\anythingllm'
# /XD takes names as well as paths — and a bare name like `storage` matches EVERY directory
# called storage at any depth (it once gutted node_modules/multer/storage). Pass the four
# runtime-state directories as full paths so only the engine root's copies are excluded.
$engineExcludeDirs = @(
    (Join-Path $engineSource '.build'),
    (Join-Path $engineSource 'storage'),
    (Join-Path $engineSource 'public'),
    (Join-Path $engineSource 'hotdir')
)
& robocopy $engineSource $engineTarget /E /XD $engineExcludeDirs /XF .env .env.* /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "copying the engine failed with exit code $LASTEXITCODE" }

# ---- 3. bundled node.exe -----------------------------------------------------------------
# Same search order as launch-fresh.ps1: per-user install, machine install, then the
# WorkBuddy-managed runtime on this dev box. Whichever is found travels with the build.
$nodeSrc = $null
$nodeCandidates = @(
    "$env:LOCALAPPDATA\Programs\nodejs\node.exe",
    "$env:ProgramFiles\nodejs\node.exe",
    "$env:ProgramFiles(x86)\nodejs\node.exe",
    (Join-Path $env:USERPROFILE '.workbuddy\binaries\node\versions')
)
foreach ($c in $nodeCandidates) {
    if (-not $c) { continue }
    if (Test-Path $c -PathType Leaf) { $nodeSrc = $c; break }
    if (Test-Path $c -PathType Container) {
        $found = Get-ChildItem -Path $c -Filter node.exe -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { $nodeSrc = $found.FullName; break }
    }
}
if (-not $nodeSrc) {
    $cmdNode = Get-Command node.exe -ErrorAction SilentlyContinue
    if ($cmdNode) { $nodeSrc = $cmdNode.Source }
}
if (-not $nodeSrc) {
    throw 'No node.exe found on this machine to bundle. Install Node.js LTS (or place a node.exe where the script can find it) and rerun.'
}
Copy-Item -LiteralPath $nodeSrc -Destination (Join-Path $target 'node.exe') -Force
Write-Host "Bundled node.exe from: $nodeSrc"

# ---- 4. per-deliverable WebView2 profile slot --------------------------------------------
New-Item -ItemType Directory -Path (Join-Path $target 'webview2-profile') -Force | Out-Null

# ---- self-check: the deliverable must be self-sufficient ---------------------------------
Write-Host "`nSelf-check $target"
Check 'exe present' (Test-Path (Join-Path $target 'OrbytideUI.exe'))
Check 'web UI content present' (Test-Path (Join-Path $target 'web\index.html'))
Check 'knowledge engine tree present' (Test-Path (Join-Path $target 'services\anythingllm\server\package.json'))
Check 'knowledge engine dependencies present' (Test-Path (Join-Path $target 'services\anythingllm\server\node_modules'))
Check 'collector dependencies present' (Test-Path (Join-Path $target 'services\anythingllm\collector\node_modules'))
Check 'bundled node.exe present' (Test-Path (Join-Path $target 'node.exe'))
# Regression canary: a bare /XD storage once deleted every nested storage dir in the copy,
# and the server died at require('./storage/disk') inside node_modules/multer.
Check 'nested node_modules folders survived the copy' `
    (Test-Path (Join-Path $target 'services\anythingllm\server\node_modules\multer\storage\disk.js'))
# ...while the engine root's own runtime state must still be excluded.
Check 'engine runtime state did not travel' `
    (-not (Test-Path (Join-Path $target 'services\anythingllm\storage')))

$bundledNode = Join-Path $target 'node.exe'
if (Test-Path $bundledNode) {
    $nodeVersion = & $bundledNode -v 2>$null
    Check 'bundled node.exe runs' ($LASTEXITCODE -eq 0 -and "$nodeVersion" -match '^v\d+') "output: $nodeVersion"
    Write-Host "  bundled node: $nodeVersion"
}

if ($script:checkFailures -gt 0) {
    throw "$($script:checkFailures) self-check failure(s) — the deliverable is NOT self-sufficient"
}
Write-Host "Deliverable is self-sufficient: $target"

# ---- optional: strip PATH of node and prove the knowledge engine boots --------------------
if (-not $Probe) {
    Write-Host "`nDone. (Run with -Probe for the real-launch proof.)"
    return
}

Write-Host "`nProbe: real launch with node stripped off PATH"

# Keep only the system dirs the GUI cannot live without. Anything node-shaped on this
# machine's PATH is deliberately absent: if the engine comes up now, it came up on the
# bundled copy and nothing else.
$savedPath = $env:PATH
$env:PATH = "$env:SystemRoot\System32;$env:SystemRoot;$env:SystemRoot\System32\Wbem"
try {
    $proc = Start-Process -FilePath (Join-Path $target 'OrbytideUI.exe') `
        -ArgumentList '--probe-anything', '--multi' `
        -WorkingDirectory $target -PassThru -WindowStyle Minimized
    if (-not $proc.WaitForExit(240000)) {
        try { $proc.Kill() } catch { }   # no Kill(true) on Windows PowerShell 5.1
        throw 'probe run timed out after 240s'
    }
    $exitCode = $proc.ExitCode

    # LogCenter writes per-process launch-<pid>.log into the resolved data root.
    $probeLog = $null
    $logDirs = @(
        (Join-Path $env:LOCALAPPDATA 'OrbytideUI\logs'),
        (Join-Path $target 'app-data\logs')
    )
    foreach ($dir in $logDirs) {
        $candidate = Join-Path $dir ("launch-{0}.log" -f $proc.Id)
        if (Test-Path $candidate) { $probeLog = $candidate; break }
    }

    Write-Host "  exit code: $exitCode"
    if ($probeLog) {
        Write-Host "  probe log: $probeLog"
        Get-Content -LiteralPath $probeLog -Encoding UTF8 | Where-Object {
            $_ -match 'Node runtime:|Node not found|Anything probe|knowledge engine|AnythingLLM'
        } | ForEach-Object { Write-Host "    $_" }
    } else {
        Write-Host "  (no launch-$($proc.Id).log found under $($logDirs -join ' or '))" -ForegroundColor Yellow
    }

    $bundledNodePath = Join-Path $target 'node.exe'
    $logOk = $false
    if ($probeLog) {
        # -SimpleMatch with a precomputed variable: passing [regex]::Escape(...) inline
        # splinters in PS 5.1 argument mode and the path lands as a stray positional.
        $logOk = [bool](Select-String -LiteralPath $probeLog -SimpleMatch -Pattern $bundledNodePath -Quiet)
    }
    Check 'engine accepted the run (exit 0)' ($exitCode -eq 0) "exit=$exitCode"
    Check 'log names the bundled node.exe' $logOk 'the engine found some other node - or none'

    if ($script:checkFailures -gt 0) {
        throw 'probe failed: the published build did not come up on its bundled node.exe'
    }
    Write-Host "`nPROBE PASS: $target boots with no node on PATH — knowledge base is out-of-the-box." -ForegroundColor Green
}
finally {
    $env:PATH = $savedPath
}
