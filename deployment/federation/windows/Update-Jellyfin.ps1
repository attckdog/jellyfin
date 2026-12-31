<#
Adds the federation feature to an existing Jellyfin 12.4 installation on Windows.
Settings, libraries, users, ffmpeg, the tray app and the service are kept.
To go back, run the official Jellyfin 12.4 installer again.
#>
[CmdletBinding()]
param(
    # Only needed if Jellyfin was not installed with the official installer
    [string]$InstallFolder,
    [string]$DataFolder
)

$ErrorActionPreference = 'Stop'
$requiredVersion = '12.4'

function Copy-Folder([string]$From, [string]$To, [string[]]$Exclude = @()) {
    $arguments = @($From, $To, '/E', '/R:2', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    if ($Exclude) { $arguments += '/XD'; $arguments += $Exclude }
    & robocopy.exe @arguments | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $From to $To failed (robocopy code $LASTEXITCODE)." }
}

$source = Join-Path $PSScriptRoot 'server'
if (-not (Test-Path (Join-Path $source 'jellyfin.dll'))) {
    throw 'The "server" folder is missing. Extract the whole zip file first.'
}

if (-not $InstallFolder) {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')
    if (-not $isAdmin) { throw 'Administrator rights are required. Start "Update Jellyfin.cmd" instead.' }

    $settings = Get-ItemProperty 'HKLM:\Software\Jellyfin\Server' -ErrorAction SilentlyContinue
    if (-not $settings) { $settings = Get-ItemProperty 'HKLM:\Software\WOW6432Node\Jellyfin\Server' -ErrorAction SilentlyContinue }
    if (-not $settings) { throw "Jellyfin is not installed. Install the official Jellyfin $requiredVersion first, then run this again." }
    $InstallFolder = $settings.InstallFolder
    $DataFolder = $settings.DataFolder
}

$InstallFolder = $InstallFolder.TrimEnd('\')
$DataFolder = "$DataFolder".TrimEnd('\')
if (-not $DataFolder -or -not (Test-Path $DataFolder)) { throw "The data folder '$DataFolder' was not found." }

$installed = (Get-Item (Join-Path $InstallFolder 'jellyfin.dll')).VersionInfo.FileVersion
if ($installed -ne $requiredVersion -and -not $installed.StartsWith("$requiredVersion.")) {
    throw "Jellyfin $installed is installed, but this package needs $requiredVersion. Older versions: update to the official $requiredVersion first. Newer versions: do not use this package, the database would not be compatible."
}

Write-Host "Jellyfin $installed in $InstallFolder"
Write-Host "Data in $DataFolder"

$service = Get-Service JellyfinServer -ErrorAction SilentlyContinue
$restart = $false
if ($service -and $service.Status -ne 'Stopped') {
    Write-Host 'Stopping the Jellyfin service...'
    Stop-Service JellyfinServer
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    $restart = $true
}

try {
    $exe = Join-Path $InstallFolder 'jellyfin.exe'
    for ($i = 0; $i -lt 10; $i++) {
        $running = @(Get-Process jellyfin -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
        if (-not $running) { break }
        Start-Sleep -Seconds 1
    }

    if ($running) { throw 'Jellyfin is still running. Right-click its tray icon, choose Exit, then run this again.' }

    $backup = "$DataFolder-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Write-Host "Saving a backup to $backup"
    # Images and caches are left out because they are large and can be downloaded again
    Copy-Folder $DataFolder $backup @((Join-Path $DataFolder 'cache'), (Join-Path $DataFolder 'log'), (Join-Path $DataFolder 'metadata'), (Join-Path $DataFolder 'transcodes'))

    Write-Host 'Copying the new server...'
    Copy-Folder $source $InstallFolder
}
finally {
    if ($restart) {
        Write-Host 'Starting the Jellyfin service...'
        Start-Service JellyfinServer
    }
}

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
if (-not $restart) { Write-Host 'Start Jellyfin again as you usually do.' }
Write-Host 'Reload the page in your browser. The new page is under Dashboard > Advanced > Connected servers.'
