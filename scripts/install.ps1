<#
.SYNOPSIS
  Installs OMI for the current Windows user (no administrator rights): the program, Start menu and desktop shortcuts, and checks.
.DESCRIPTION
  Uses artifacts\OMI if it exists (or the folder given with -Source); otherwise it publishes OMI from this source tree first,
  which needs the .NET 10 SDK. Re-running it upgrades an existing installation; the data folder (%LOCALAPPDATA%\OMI) is never touched.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\install.ps1
#>
param(
    [string]$Source,
    [switch]$NoDesktopShortcut,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Source) {
    $Source = Join-Path $root 'artifacts\OMI'
}

if (-not (Test-Path (Join-Path $Source 'Omi.Desktop.exe'))) {
    Write-Host 'No published OMI found: building it from source first ...'
    & (Join-Path $PSScriptRoot 'publish.ps1')
}

$target = Join-Path $env:LOCALAPPDATA 'Programs\OMI'
Write-Host "Installing to $target ..."

# An upgrade replaces the program files, so a running OMI is stopped first (Telegram resumes when it starts again).
Get-Process Omi.Desktop, Omi.RuntimeHost -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
New-Item -ItemType Directory -Force $target | Out-Null
robocopy $Source $target /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "Copying the program failed (robocopy exit code $LASTEXITCODE)."
}

$exe = Join-Path $target 'Omi.Desktop.exe'
$shell = New-Object -ComObject WScript.Shell
function New-OmiShortcut([string]$path) {
    $shortcut = $shell.CreateShortcut($path)
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $target
    $shortcut.IconLocation = "$exe,0"
    $shortcut.Description = 'OMI - personal AI assistant'
    $shortcut.Save()
}

New-OmiShortcut (Join-Path ([Environment]::GetFolderPath('Programs')) 'OMI.lnk')
if (-not $NoDesktopShortcut) {
    New-OmiShortcut (Join-Path ([Environment]::GetFolderPath('Desktop')) 'OMI.lnk')
}

Write-Host ''
Write-Host 'Checks:'

# The wake word is recognized locally by Windows: an English speech recognizer must be installed.
try {
    Add-Type -AssemblyName System.Speech
    $english = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers() | Where-Object { $_.Culture.TwoLetterISOLanguageName -eq 'en' }
    if ($english) {
        Write-Host '  [ok] English speech recognizer (wake word)'
    } else {
        Write-Host '  [!]  No English speech recognizer: the wake word will not work. Add one in Settings > Time & language > Speech.'
    }
} catch {
    Write-Host '  [!]  Could not check the speech recognizer.'
}

# The OMI browser uses an installed Edge or Chrome; without either, Playwright's Chromium is downloaded once (about 115 MB).
$browsers = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
    "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe"
)
if ($browsers | Where-Object { Test-Path $_ }) {
    Write-Host '  [ok] Browser for web control (Edge or Chrome)'
} else {
    $playwright = Join-Path $target 'playwright.ps1'
    if (Test-Path $playwright) {
        Write-Host '  [..] No Edge or Chrome: installing the browser engine for web control ...'
        powershell -NoProfile -ExecutionPolicy Bypass -File $playwright install chromium
    } else {
        Write-Host '  [!]  No Edge or Chrome found: web control will not work until one is installed.'
    }
}

Write-Host ''
Write-Host 'OMI is installed. Next: open Settings (CFG) and either restore your backup, or enter your keys.'
if (-not $NoLaunch) {
    Start-Process $exe
}
