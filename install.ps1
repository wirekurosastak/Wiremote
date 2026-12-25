<#
.SYNOPSIS
Installs Wiremote for the current user on Windows.

.DESCRIPTION
  .\install.ps1 install     Install, or update to the file next to this script
  .\install.ps1 update      Download the newest release and install it
  .\install.ps1 uninstall   Remove the program; keeps settings and paired devices

Everything runs as a normal user. Only the firewall rule needs an administrator, and asks for one.
#>
param(
    [Parameter(Mandatory)][ValidateSet('install', 'update', 'uninstall')][string]$Action,
    [switch]$SkipFirewall
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = 'wirekurosastak/Wiremote'
$asset = 'Wiremote-windows-x64.exe'
$dir = Join-Path $env:LOCALAPPDATA 'Programs\Wiremote'
$exe = Join-Path $dir 'Wiremote.exe'
$log = Join-Path $env:LOCALAPPDATA 'Wiremote\server.log'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$rules = 'Wiremote', 'Wiremote discovery'

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')
}

# Runs a script block as administrator, with one prompt.
function Invoke-Elevated([string]$script) {
    if (Test-Admin) { Invoke-Expression $script; return }
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    try { Start-Process powershell -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList '-NoProfile', '-EncodedCommand', $encoded }
    catch { Write-Warning 'The firewall was not changed. Phones may not reach this PC.' }
}

function Stop-Wiremote {
    Get-Process Wiremote -ErrorAction SilentlyContinue | Where-Object Path -eq $exe | Stop-Process -Force
    for ($i = 0; $i -lt 50 -and (Get-Process Wiremote -ErrorAction SilentlyContinue | Where-Object Path -eq $exe); $i++) { Start-Sleep -Milliseconds 100 }
}

function Get-Release {
    $temp = Join-Path $env:TEMP "wiremote-$([Guid]::NewGuid())"
    New-Item -ItemType Directory $temp | Out-Null
    $url = "https://github.com/$repo/releases/latest/download"
    Write-Host '==> Downloading the newest release'
    Invoke-WebRequest "$url/$asset" -OutFile (Join-Path $temp $asset) -UseBasicParsing
    Invoke-WebRequest "$url/SHA256SUMS" -OutFile (Join-Path $temp 'SHA256SUMS') -UseBasicParsing
    Join-Path $temp $asset
}

function Test-Checksum([string]$file) {
    $sums = Join-Path (Split-Path $file) 'SHA256SUMS'
    $line = Get-Content $sums | Where-Object { $_ -match "^([0-9a-f]{64}) [ *]$([regex]::Escape($asset))$" }
    if (-not $line) { throw "SHA256SUMS does not list $asset." }
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $line.Substring(0, 64)) { throw "The checksum of $asset does not match." }
}

if ($Action -eq 'uninstall') {
    Stop-Wiremote
    Remove-ItemProperty $run Wiremote -ErrorAction SilentlyContinue
    if (Test-Path $exe) { Remove-Item $exe }
    if ((Test-Path $dir) -and -not (Get-ChildItem $dir)) { Remove-Item $dir }
    $path = [Environment]::GetEnvironmentVariable('Path', 'User')
    [Environment]::SetEnvironmentVariable('Path', (($path -split ';' | Where-Object { $_ -and $_ -ne $dir }) -join ';'), 'User')
    if (-not $SkipFirewall) { Invoke-Elevated "Remove-NetFirewallRule -DisplayName '$($rules -join "','")' -ErrorAction SilentlyContinue" }
    Write-Host "==> Wiremote is removed. Your settings stay in $env:APPDATA\Wiremote, and the paired devices in $env:LOCALAPPDATA\Wiremote."
    return
}

$local = Join-Path $PSScriptRoot $asset
if ($Action -eq 'install' -and (Test-Path $local)) {
    $source = $local
    if (Test-Path (Join-Path $PSScriptRoot 'SHA256SUMS')) { Test-Checksum $source }
} else {
    $source = Get-Release
    Test-Checksum $source
}

Stop-Wiremote
New-Item -ItemType Directory $dir, (Split-Path $log) -Force | Out-Null
Copy-Item $source $exe -Force
Unblock-File $exe
Write-Host "==> Installed Wiremote $(& $exe version) to $dir"

# Starts at login as the normal user. conhost --headless runs a console program without a window.
$conhost = Join-Path $env:SystemRoot 'System32\conhost.exe'
$arguments = "--headless `"$exe`" serve --log-file `"$log`""
# A fresh account does not have this key yet.
if (-not (Test-Path $run)) { New-Item $run | Out-Null }
Set-ItemProperty $run Wiremote "`"$conhost`" $arguments"
Start-Process $conhost $arguments

$path = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($path -split ';') -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path', "$path;$dir".TrimStart(';'), 'User') }

if (-not $SkipFirewall) {
    # Only this program, only on networks marked as private, and only from the same network.
    Invoke-Elevated @"
Remove-NetFirewallRule -DisplayName '$($rules -join "','")' -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName 'Wiremote' -Direction Inbound -Action Allow -Program '$exe' -Protocol TCP -LocalPort 8765 -Profile Private -RemoteAddress LocalSubnet | Out-Null
New-NetFirewallRule -DisplayName 'Wiremote discovery' -Direction Inbound -Action Allow -Program '$exe' -Protocol UDP -LocalPort 5353 -Profile Private -RemoteAddress LocalSubnet | Out-Null
"@
}

for ($i = 0; $i -lt 50; $i++) {
    & $exe status *> $null
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Milliseconds 200
}
if ($LASTEXITCODE -ne 0) { throw "Wiremote did not start. See $log" }
Write-Host '==> Wiremote is running, and starts when you log in.'
Write-Host "`nOpen a new terminal and pair your phone:   wiremote pair"
