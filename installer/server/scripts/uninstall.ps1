# Odinštalovanie RSX Portálu. Nikdy neodinštaluje .NET a nemení cudzie položky TSAppAllowList.
param([switch] $KeepData)
. (Join-Path $PSScriptRoot 'common.ps1')
$ErrorActionPreference = 'Continue'
Write-Log "=== Odinštalovanie (ponechať dáta: $KeepData) ==="

if (Get-Service RsxPortal -ErrorAction SilentlyContinue) {
    Stop-Service RsxPortal -Force -ErrorAction SilentlyContinue
    & sc.exe delete RsxPortal | Out-Null
    Write-Log 'Služba RsxPortal odstránená'
}

Get-NetFirewallRule -Group 'RSX Portal' -ErrorAction SilentlyContinue | Remove-NetFirewallRule

# Len vlastné RemoteApp položky (prefix RSX_ a značka RsxManaged=1)
$apps = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Terminal Server\TSAppAllowList\Applications'
if (Test-Path $apps) {
    Get-ChildItem $apps | Where-Object { $_.PSChildName -like 'RSX_*' -and (Get-ItemProperty $_.PSPath).RsxManaged -eq 1 } | ForEach-Object {
        Remove-Item $_.PSPath -Recurse -Force
        Write-Log "Odstránená RemoteApp $($_.PSChildName)"
    }
}

if (-not $KeepData) {
    Get-ChildItem Cert:\LocalMachine\My | Where-Object FriendlyName -eq 'RSX Portal (self-signed)' | Remove-Item -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $DataDir -ErrorAction SilentlyContinue
}
exit 0
