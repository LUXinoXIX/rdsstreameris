# Streamovacie jadro: guacd (Apache Guacamole 1.6) v izolovanej WSL2 distribúcii RsxGuacd.
# Distribúciu importuje a spúšťa plánovaná úloha "RSX guacd" pod zvoleným účtom (WSL distribúcie sú per-používateľ).
# Návratový kód 3010 = treba reštart (zapnutie WSL); úloha po reštarte dokončí import sama.
param([Parameter(Mandatory)] [string] $ParamsFile)
. (Join-Path $PSScriptRoot 'common.ps1')
$P = Read-Params $ParamsFile
Write-Log "=== Streamovacie jadro (WSL2) ==="

$wslDir = Join-Path $P.InstallDir 'wsl'
$rootfs = Join-Path $wslDir 'guacd-rootfs.tar.gz'
$distroDir = Join-Path $DataDir 'wsl\RsxGuacd'
New-Item -ItemType Directory -Force -Path $distroDir | Out-Null
& icacls.exe (Join-Path $DataDir 'wsl') /grant "$($P.TaskUser):(OI)(CI)F" | Out-Null

# 1) Skript, ktorý spúšťa plánovaná úloha
$runner = Join-Path $wslDir 'start-guacd.ps1'
@"
# Generované inštalátorom RSX Portálu. Spúšťa guacd vo WSL2 (plánovaná úloha "RSX guacd").
`$ErrorActionPreference = 'Continue'
`$log = '$($LogDir)\guacd.log'
function L([string]`$m) { Add-Content -Path `$log -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), `$m) -Encoding UTF8 }
`$names = (& wsl.exe -l -q) -replace "``0", '' | ForEach-Object { `$_.Trim() } | Where-Object { `$_ }
if (`$names -notcontains 'RsxGuacd') {
    L 'Importujem distribúciu RsxGuacd…'
    & wsl.exe --import RsxGuacd '$distroDir' '$rootfs' --version 2 2>&1 | ForEach-Object { L (`$_ -replace "``0", '') }
}
L 'Spúšťam guacd'
& wsl.exe -d RsxGuacd -u guacd -- /bin/sh -c 'mkdir -p /home/guacd/drives && LD_LIBRARY_PATH=/opt/guacamole/lib exec /opt/guacamole/sbin/guacd -b 0.0.0.0 -l 4822 -f -L info' 2>&1 |
    ForEach-Object { L (`$_ -replace "``0", '') }
L "guacd skončil (kód `$LASTEXITCODE)"
exit 1
"@ | Set-Content -Path $runner -Encoding UTF8

# 2) WSL zapnuté?
$needReboot = $false
$wslF = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Windows-Subsystem-Linux
$vmpF = Get-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform
if ($wslF.State -ne 'Enabled' -or $vmpF.State -ne 'Enabled') {
    Write-Log 'Zapínam WSL2 (wsl --install --no-distribution)…'
    & wsl.exe --install --no-distribution 2>&1 | ForEach-Object { Write-Log ($_ -replace "`0", '') }
    if ($LASTEXITCODE -ne 0) {
        Write-Log 'wsl --install zlyhal, zapínam funkcie cez DISM'
        Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Windows-Subsystem-Linux -NoRestart -All | Out-Null
        Enable-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform -NoRestart -All | Out-Null
    }
    $needReboot = $true
} else {
    & wsl.exe --update 2>&1 | Out-Null
}

# 3) Plánovaná úloha pri štarte servera (beží stále, watchdog portálu ju vie znova spustiť)
$taskName = 'RSX guacd'
$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existing -and -not $P.TaskPassword) {
    Write-Log 'Plánovaná úloha už existuje a heslo nebolo zadané – ponechávam ju.'
} else {
    if ($existing) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$runner`""
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $trigger.Delay = 'PT30S'
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
        -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings `
        -User $P.TaskUser -Password $P.TaskPassword -RunLevel Highest -Description 'RSX Portál: streamovacie jadro guacd vo WSL2' | Out-Null
    Write-Log "Plánovaná úloha '$taskName' pod účtom $($P.TaskUser)"
}

if ($needReboot) { Write-Log 'WSL2 bolo zapnuté – treba reštartovať server. guacd sa spustí automaticky po reštarte.'; exit 3010 }

Start-ScheduledTask -TaskName $taskName
if (Wait-Port '127.0.0.1' 4822 180) { Write-Log 'guacd beží na 127.0.0.1:4822'; exit 0 }
Write-Log "UPOZORNENIE: guacd zatiaľ neodpovedá. Pozrite $LogDir\guacd.log"
exit 2
