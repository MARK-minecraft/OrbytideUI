<#
.SYNOPSIS
    Builds (or merely validates) the OrbytideUI Inno Setup package.

.DESCRIPTION
    -Check   validates the .iss structure and that a published build exists; no Inno Setup needed.
    default  compiles the installer with ISCC.exe and prints the output path.
    -Iscc    path to ISCC.exe when it is not in the usual install locations.

    Inno Setup 6.3+ is required for DownloadTemporaryFile (WebView2 bootstrap).
#>
[CmdletBinding()]
param(
    [string] $Iscc,
    [switch] $Check
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$iss = Join-Path $PSScriptRoot 'OrbytideUI.iss'
$publishedExe = Join-Path $root 'prototype\publish\fresh-build\OrbytideUI.exe'
$out = Join-Path $root 'prototype\publish\installer'

if (-not (Test-Path $iss)) { throw "Missing installer script: $iss" }
if (-not (Test-Path $publishedExe)) {
    throw "No published build at $publishedExe`nRun: dotnet publish prototype/NativeAssistantPrototype.csproj -c Release -o prototype/publish/fresh-build"
}

$script = Get-Content -Raw -LiteralPath $iss
$sections = @('[Setup]', '[Languages]', '[Files]', '[Icons]', '[Run]', '[UninstallDelete]', '[Code]')
$missing = @($sections | Where-Object { -not $script.Contains($_) })
if ($missing.Count) { throw "Missing .iss sections: $($missing -join ', ')" }
if (-not $script.Contains('AppMutex=Local\OrbytideUI.Instance')) {
    throw 'AppMutex must match InstanceChannel.BaseMutexName, otherwise upgrading cannot close the running app.'
}
if (-not $script.Contains('DownloadTemporaryFile')) {
    throw 'WebView2 bootstrap download is missing.'
}

$size = [math]::Round(((Get-Item $publishedExe).Length / 1MB), 1)
Write-Host "Checked $iss against the published build ($size MB exe)."
if ($Check) { exit 0 }

if (-not $Iscc) {
    $Iscc = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}

if (-not $Iscc -or -not (Test-Path $Iscc)) {
    Write-Error 'Inno Setup 6.3+ not found. Install it with: winget install --id JRSoftware.InnoSetup -e  then rerun with -Iscc <path>.'
    exit 2
}

Write-Host "Compiling with $Iscc ..."
& $Iscc $iss
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

New-Item -ItemType Directory -Path $out -Force | Out-Null
Get-ChildItem -LiteralPath $out -Filter '*.exe' | ForEach-Object {
    Write-Host "Installer: $($_.FullName)  ($([math]::Round($_.Length / 1MB, 1)) MB)"
}
