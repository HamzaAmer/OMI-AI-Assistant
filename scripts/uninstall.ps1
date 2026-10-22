<#
.SYNOPSIS
  Removes OMI from this Windows user: the program, its shortcuts and its start-at-login entries.
.DESCRIPTION
  By default the owner's data stays. To leave nothing of yours on a PC that is not yours:
    -RemoveData         sends the data folder (memory, keys, history) to the Recycle Bin. Make a backup first.
    -RemoveEnvironment  removes OMI's keys and settings from this user's Windows environment variables.
  Each of those asks before it acts, unless -Force is given.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveData -RemoveEnvironment
#>
param(
    [switch]$RemoveData,
    [switch]$RemoveEnvironment,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

function Confirm-Step([string]$question) {
    if ($Force) {
        return $true
    }

    return (Read-Host "$question [y/N]") -match '^(y|yes)$'
}

Get-Process Omi.Desktop, Omi.RuntimeHost -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

$target = Join-Path $env:LOCALAPPDATA 'Programs\OMI'
if (Test-Path $target) {
    Remove-Item $target -Recurse -Force
    Write-Host "Removed the program: $target"
}

foreach ($link in (Join-Path ([Environment]::GetFolderPath('Programs')) 'OMI.lnk'), (Join-Path ([Environment]::GetFolderPath('Desktop')) 'OMI.lnk')) {
    if (Test-Path $link) {
        Remove-Item $link -Force
        Write-Host "Removed the shortcut: $link"
    }
}

$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
foreach ($name in 'OMI Runtime', 'OMI Desktop', 'JARVIS Runtime', 'JARVIS Desktop') {
    if (Get-ItemProperty -Path $run -Name $name -ErrorAction SilentlyContinue) {
        Remove-ItemProperty -Path $run -Name $name
        Write-Host "Removed the start-at-login entry: $name"
    }
}

if ($RemoveData) {
    Add-Type -AssemblyName Microsoft.VisualBasic
    foreach ($folder in (Join-Path $env:LOCALAPPDATA 'OMI'), (Join-Path $env:LOCALAPPDATA 'JARVIS')) {
        if ((Test-Path $folder) -and (Confirm-Step "Send OMI's data folder $folder to the Recycle Bin? Make a backup first.")) {
            [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($folder, 'OnlyErrorDialogs', 'SendToRecycleBin')
            Write-Host "Sent to the Recycle Bin: $folder (empty the Recycle Bin to remove it for good)"
        }
    }
}

if ($RemoveEnvironment) {
    $known = 'GROQ_API_KEY', 'GEMINI_API_KEY', 'OPENROUTER_API_KEY', 'CEREBRAS_API_KEY', 'CLOUDFLARE_ACCOUNT_ID', 'CLOUDFLARE_API_TOKEN', 'ELEVENLABS_API_KEY'
    $names = [Environment]::GetEnvironmentVariables('User').Keys | Where-Object { $_ -like 'OMI_*' -or $_ -like 'JARVIS_*' -or $known -contains $_ }
    if (-not $names) {
        Write-Host 'No OMI keys or settings in this user''s environment variables.'
    } elseif (Confirm-Step ("Remove these user environment variables: " + ($names -join ', ') + "?")) {
        foreach ($name in $names) {
            [Environment]::SetEnvironmentVariable($name, $null, 'User')
        }

        Write-Host ('Removed: ' + ($names -join ', '))
    }
}

Write-Host 'Done.'
