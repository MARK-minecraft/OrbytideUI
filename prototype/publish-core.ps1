<#
.SYNOPSIS
    Publishes a small core package without the optional sing-box binary.

.DESCRIPTION
    The proxy C# types still compile (ProxyHttp is used by chat HTTP clients), but without
    sing-box.exe the host disables proxy commands and the page hides the entry points. The
    full package stays in publish/fresh-build; this script mirrors it to publish/core while
    excluding the ~92 MB proxy binary pair.

    Use -NoBuild when publish/fresh-build is already up to date.
#>
[CmdletBinding()]
param([switch] $NoBuild)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$full = Join-Path $root 'publish\fresh-build'
$core = Join-Path $root 'publish\core'
$project = Join-Path $root 'NativeAssistantPrototype.csproj'

if (-not $NoBuild) {
    Write-Host 'Publishing the full build first...'
    & dotnet publish $project -c Release -o $full --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not (Test-Path (Join-Path $full 'OrbytideUI.exe'))) {
    throw "No published app in $full"
}

# The knowledge engine ships beside the exe as services/anythingllm. Its node_modules is
# produced by services/anythingllm/prepare.ps1 and is copied as-is; runtime state
# (database, documents, hotdir, build markers) is left behind.
$engine = Join-Path (Split-Path -Parent $root) 'services\anythingllm'
if (Test-Path $engine) {
    Write-Host 'Copying the AnythingLLM engine...'
    $engineTarget = Join-Path $full 'services\anythingllm'
    # Full paths, not bare names: /XD storage would otherwise delete every nested
    # directory called storage (e.g. node_modules/multer/storage).
    $engineExcludeDirs = @(
        (Join-Path $engine '.build'),
        (Join-Path $engine 'storage'),
        (Join-Path $engine 'public'),
        (Join-Path $engine 'hotdir')
    )
    & robocopy $engine $engineTarget /E /XD $engineExcludeDirs /XF .env .env.* /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copying the engine failed with exit code $LASTEXITCODE" }
} else {
    Write-Host 'No services/anythingllm in the repo; published build has no knowledge engine.'
}

# Bundle node.exe next to the exe (same search as launch-fresh.ps1 / publish-stage.ps1):
# a GUI launch inherits no dev PATH, and a package without node is a package whose
# knowledge base says "找不到 Node.js". It rides into publish/core through the mirror below.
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
if (-not $nodeSrc) { $cmdNode = Get-Command node.exe -ErrorAction SilentlyContinue; if ($cmdNode) { $nodeSrc = $cmdNode.Source } }
if ($nodeSrc) {
    Copy-Item -LiteralPath $nodeSrc -Destination (Join-Path $full 'node.exe') -Force
    Write-Host "Bundled node.exe from: $nodeSrc"
} else {
    Write-Warning 'node.exe not found - the package will not be able to start the knowledge engine'
}

# /MIR makes core an exact mirror of fresh-build; the two proxy binaries are left out.
# robocopy uses 0-7 for success, 8+ for failure.
& robocopy $full $core /MIR /XD webview2-profile /XF sing-box.exe libcronet.dll /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

$fullBytes = (Get-ChildItem -LiteralPath $full -Recurse -File | Measure-Object -Property Length -Sum).Sum
$coreBytes = (Get-ChildItem -LiteralPath $core -Recurse -File | Measure-Object -Property Length -Sum).Sum
$fullMb = [math]::Round($fullBytes / 1MB, 1)
$coreMb = [math]::Round($coreBytes / 1MB, 1)
$saved = if ($fullBytes -gt 0) { [math]::Round(100 * ($fullBytes - $coreBytes) / $fullBytes, 1) } else { 0 }

Write-Host "Core package : $core ($coreMb MB)"
Write-Host "Full package : $full ($fullMb MB)"
Write-Host "Size saved   : $saved%"
Write-Host "Launch it with: $(Join-Path $core 'OrbytideUI.exe')"
