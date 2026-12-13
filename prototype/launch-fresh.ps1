<#
.SYNOPSIS
  OrbytideUI launcher. Publishes into one fixed folder (publish\current) and starts it.

.DESCRIPTION
  Until now every launch got a new folder and a renamed exe, because a hung predecessor could
  block the new build via file locks. That hack is retired: one instance per user is now
  enforced by a mutex, so a double-click activates the running window instead of starting a
  second copy, and there is nothing left to collide with.

  -Fresh keeps the old behaviour (tryN + renamed exe) for side-by-side A/B testing.

USAGE
  powershell -ExecutionPolicy Bypass -File launch-fresh.ps1
  powershell -ExecutionPolicy Bypass -File launch-fresh.ps1 -Fresh
#>
param(
    [string]$SourceBuild = "publish\fresh-build",
    [switch]$NoLaunch,           # prepare the folder but do not start the exe
    [switch]$Fresh,              # legacy: unique tryN folder + renamed exe
    [int]$KeepLast = 2
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$publishRoot = Join-Path $root 'publish'
$source = Join-Path $root $SourceBuild

if (-not (Test-Path (Join-Path $source 'OrbytideUI.exe'))) {
    throw "Source build not found: $source (run dotnet publish first)"
}

function Remove-FolderWithRetry([string]$path) {
    for ($i = 0; $i -lt 3; $i++) {
        try {
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
            return $true
        } catch {
            Start-Sleep -Milliseconds 400
        }
    }
    return $false
}

if (-not $Fresh) {
    # ---- fixed folder -----------------------------------------------------------------------
    $target = Join-Path $publishRoot 'current'
    $exeName = 'OrbytideUI.exe'

    # A running copy holds its own DLLs open. Ask it to close instead of failing halfway
    # through the copy and leaving a mixed build behind. Reading .Path throws when the process
    # belongs to another session, so a path we cannot read is treated as "not ours" rather than
    # aborting the publish.
    function Get-ProcessPathStrict($process) {
        try { return $process.Path } catch { return $null }
    }
    $ours = {
        Get-Process -Name 'OrbytideUI' -ErrorAction SilentlyContinue | Where-Object {
            $path = Get-ProcessPathStrict $_
            $path -and $path.StartsWith($target, 'OrdinalIgnoreCase')
        }
    }
    $running = & $ours
    if ($running) {
        Write-Host "Closing the running copy (pid $($running.Id)) before publishing…"
        $running | ForEach-Object { try { $_.CloseMainWindow() | Out-Null } catch { } }
        Start-Sleep -Seconds 2
        $running = & $ours
        if ($running) {
            $running | ForEach-Object { try { Stop-Process -Id $_.Id -Force } catch { } }
            Start-Sleep -Milliseconds 600
        }
    }

    New-Item -ItemType Directory -Path $target -Force | Out-Null
    # Mirror the build instead of "delete everything, then copy": the old two-step left a
    # half-published folder whenever the copy was interrupted. /MIR would delete the WebView2
    # profile and the bundled node.exe because they are not part of the publish output, so both
    # are excluded by name. Exit codes 0-7 mean success for robocopy.
    $robolog = Join-Path $publishRoot 'publish.log'
    robocopy $source $target /MIR /XD webview2-profile /XF node.exe /R:1 /W:1 /NFL /NDL /NJH /NJS /NP |
        Out-File -FilePath $robolog -Encoding utf8
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed with code $LASTEXITCODE (see $robolog)"
    }

    $renamed = Join-Path $target $exeName
    Write-Host "Prepared $target"
}
else {
    # ---- legacy: unique tryN + renamed exe --------------------------------------------------
    $existing = Get-ChildItem -Path $publishRoot -Directory -Filter 'try*' -ErrorAction SilentlyContinue |
        ForEach-Object { if ($_.Name -match '^try(\d+)$') { [int]$Matches[1] } }
    $next = if ($existing) { ($existing | Measure-Object -Maximum).Maximum + 1 } else { 1 }
    $target = Join-Path $publishRoot ("try{0}" -f $next)
    $exeName = "Orbytideuitry{0}.exe" -f $next

    Write-Host "Preparing try$next -> $exeName"

    $old = @($existing | Sort-Object | Select-Object -First ([Math]::Max(0, $existing.Count - $KeepLast)))
    foreach ($n in $old) {
        $oldPath = Join-Path $publishRoot ("try{0}" -f $n)
        if (Remove-FolderWithRetry $oldPath) { Write-Host "  removed old copy: try$n" }
        else { Write-Warning "  could not remove try$n (locked by a hung process?)" }
    }

    if (Test-Path $target) { Remove-FolderWithRetry $target | Out-Null }
    Copy-Item -LiteralPath $source -Destination $target -Recurse -Force
    $renamed = Join-Path $target $exeName
    Move-Item -LiteralPath (Join-Path $target 'OrbytideUI.exe') -Destination $renamed -Force

    # The .NET apphost looks for a DLL named after the EXE, so the app assembly and its
    # sidecar JSON must be cloned under the new name or the process exits with code 1.
    $baseName = [IO.Path]::GetFileNameWithoutExtension($exeName)
    foreach ($ext in @('dll', 'deps.json', 'runtimeconfig.json')) {
        $src = Join-Path $target ("OrbytideUI.$ext")
        $dst = Join-Path $target ("$baseName.$ext")
        if (Test-Path $src) { Copy-Item -LiteralPath $src -Destination $dst -Force }
    }
}

# The knowledge engine is not a .NET content item: its production node_modules tree is prepared
# separately and can be large. Mirror the prepared runtime, never its databases or secrets.
# Full paths, not bare names: /XD storage would otherwise delete every nested directory
# called storage (it gutted node_modules/multer/storage once).
$engine = Join-Path (Split-Path -Parent $root) 'services\anythingllm'
if (Test-Path $engine) {
    Write-Host '  copying the prepared AnythingLLM engine'
    $engineTarget = Join-Path $target 'services\anythingllm'
    $engineExcludeDirs = @(
        (Join-Path $engine '.build'),
        (Join-Path $engine 'storage'),
        (Join-Path $engine 'public'),
        (Join-Path $engine 'hotdir')
    )
    robocopy $engine $engineTarget /E /XD $engineExcludeDirs /XF .env .env.* /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copying the AnythingLLM engine failed with code $LASTEXITCODE" }
}

# Each folder gets its own WebView2 profile (the app binds it to the exe directory).
New-Item -ItemType Directory -Path (Join-Path $target 'webview2-profile') -Force | Out-Null

# Bundle Node.js next to the exe: GUI launches inherit no dev PATH, so AnythingLLM's
# node lookup would otherwise fail. Pick up whichever node is available to this shell.
$nodeSrc = $null
$nodeCandidates = @(
    "$env:LOCALAPPDATA\Programs\nodejs\node.exe",
    "$env:ProgramFiles\nodejs\node.exe",
    (Join-Path $env:USERPROFILE '.workbuddy\binaries\node\versions')
)
foreach ($c in $nodeCandidates) {
    if (Test-Path $c -PathType Leaf) { $nodeSrc = $c; break }
    if (Test-Path $c -PathType Container) {
        $found = Get-ChildItem -Path $c -Filter node.exe -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { $nodeSrc = $found.FullName; break }
    }
}
if (-not $nodeSrc) { $cmdNode = Get-Command node.exe -ErrorAction SilentlyContinue; if ($cmdNode) { $nodeSrc = $cmdNode.Source } }
if ($nodeSrc) {
    Copy-Item -LiteralPath $nodeSrc -Destination (Join-Path $target 'node.exe') -Force
    Write-Host "  bundled node.exe from: $nodeSrc"
} else {
    Write-Warning "  node.exe not found - AnythingLLM will not start"
}

Write-Host "  ready: $renamed"
Write-Host "  profile: $(Join-Path $target 'webview2-profile')"

if ($NoLaunch) { Write-Host "NoLaunch set - not starting."; return }

# ---- launch detached from this shell --------------------------------------------------------
$proc = Start-Process -FilePath $renamed -WorkingDirectory $target -PassThru
Start-Sleep -Seconds 5
$proc.Refresh()
if ($proc.HasExited) {
    Write-Warning "Exited immediately with code $($proc.ExitCode). Check launch-*.log next to the exe."
    exit 1
}
Write-Host "  running pid=$($proc.Id) title=[$($proc.MainWindowTitle)]"
Write-Host "  (An empty title inside a sandboxed shell is normal; the real desktop window opens normally.)"
