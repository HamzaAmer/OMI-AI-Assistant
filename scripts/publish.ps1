<#
.SYNOPSIS
  Builds OMI as a stand-alone program (no .NET needed on the target PC) into artifacts\OMI, plus artifacts\OMI-win-x64.zip.
.DESCRIPTION
  The Desktop and the always-on runtime are published into the same folder: the Desktop starts the runtime that sits next to it.
  Only the artifacts folder is replaced; nothing outside the repository is touched.
#>
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$output = Join-Path $artifacts 'OMI'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK not found. Install it once with:  winget install Microsoft.DotNet.SDK.10'
}

if (Test-Path $output) {
    Remove-Item $output -Recurse -Force
}

New-Item -ItemType Directory -Force $output | Out-Null
foreach ($project in 'Omi.RuntimeHost', 'Omi.Desktop') {
    Write-Host "Publishing $project ..."
    # PlaywrightPlatform=win keeps only the Windows browser driver (Playwright otherwise ships Linux and macOS ones, ~480 MB);
    # SatelliteResourceLanguages keeps only the framework messages OMI can show.
    dotnet publish (Join-Path $root "src\$project\$project.csproj") -c $Configuration -r $Runtime --self-contained true -o $output `
        -p:DebugType=none -p:PlaywrightPlatform=win -p:SatelliteResourceLanguages=en%3Bar --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing $project failed."
    }
}

foreach ($exe in 'Omi.Desktop.exe', 'Omi.RuntimeHost.exe') {
    if (-not (Test-Path (Join-Path $output $exe))) {
        throw "$exe is missing from the published folder."
    }
}

$zip = Join-Path $artifacts "OMI-$Runtime.zip"
if (Test-Path $zip) {
    Remove-Item $zip -Force
}

Compress-Archive -Path (Join-Path $output '*') -DestinationPath $zip
Write-Host ''
Write-Host "OMI published to: $output"
Write-Host "Zip:              $zip"
