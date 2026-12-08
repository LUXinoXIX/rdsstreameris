# Nainštaluje rolu RD Session Host (bez Connection Brokera a bez RDS kolekcie).
. (Join-Path $PSScriptRoot 'common.ps1')
$f = Get-WindowsFeature -Name RDS-RD-Server
if ($f.Installed) { Write-Log 'RD Session Host je už nainštalovaný.'; exit 0 }
Write-Log 'Inštalujem rolu RD Session Host…'
$r = Install-WindowsFeature -Name RDS-RD-Server -IncludeManagementTools
Write-Log "Výsledok: $($r.ExitCode), reštart: $($r.RestartNeeded)"
if ($r.RestartNeeded -eq 'Yes') { exit 3010 }
exit 0
