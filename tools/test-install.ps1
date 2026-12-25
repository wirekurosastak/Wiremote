# Tests install.ps1 for real. Only for CI machines: it installs Wiremote for the current user.
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'Only for CI.' }
function Check([string]$what, [scriptblock]$test) {
    if (-not (& $test)) { Get-Content "$env:LOCALAPPDATA\Wiremote\server.log" -ErrorAction SilentlyContinue; throw "FAILED: $what" }
    Write-Host "ok  $what"
}
$exe = "$env:LOCALAPPDATA\Programs\Wiremote\Wiremote.exe"
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Copy-Item install.ps1 dist
Push-Location dist
Get-ChildItem Wiremote-windows-x64.exe | ForEach-Object { "$((Get-FileHash $_).Hash.ToLower())  $($_.Name)" } | Set-Content SHA256SUMS
foreach ($round in 1, 2) {
    .\install.ps1 install
    Check "round ${round}: it runs and answers" { (& $exe status | Out-String) -match 'Fingerprint' }
}
Check 'it has no window' { -not (Get-Process Wiremote | Where-Object MainWindowHandle -ne 0) }
Check 'it starts at login' { (Get-ItemProperty $run).Wiremote -match 'serve' }
Check 'the firewall rule covers private networks only' {
    $r = Get-NetFirewallRule -DisplayName Wiremote
    @($r).Count -eq 1 -and "$($r.Profile)" -eq 'Private' -and ($r | Get-NetFirewallAddressFilter).RemoteAddress -eq 'LocalSubnet'
}
Check 'the log is written' { (Get-Content "$env:LOCALAPPDATA\Wiremote\server.log" | Out-String) -match 'running on port 8765' }
Add-Content SHA256SUMS ''
(Get-Content SHA256SUMS) -replace '^.', 'x' | Set-Content SHA256SUMS
Check 'a wrong checksum is refused' { try { .\install.ps1 install; $false } catch { $true } }
.\install.ps1 uninstall
Check 'uninstall removes everything but the data' {
    -not (Test-Path $exe) -and -not (Get-ItemProperty $run).Wiremote -and -not (Get-Process Wiremote -ErrorAction SilentlyContinue) `
        -and -not (Get-NetFirewallRule -DisplayName Wiremote -ErrorAction SilentlyContinue) -and (Test-Path "$env:LOCALAPPDATA\Wiremote\devices.json", "$env:LOCALAPPDATA\Wiremote\certificate.pfx") -contains $true
}
Pop-Location
