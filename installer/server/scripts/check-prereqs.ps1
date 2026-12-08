# Kontrola predpokladov pre RSX Portál. Výstup: riadky kluc=hodnota do súboru -Out (UTF-8).
param([Parameter(Mandatory)] [string] $Out)
$ErrorActionPreference = 'SilentlyContinue'
$r = [ordered]@{}

$os = Get-CimInstance Win32_OperatingSystem
$r.os = $os.Caption
$r.osbuild = [int]$os.BuildNumber
$r.isserver = [int]($os.ProductType -ne 1)
$r.server2025 = [int]($os.ProductType -ne 1 -and [int]$os.BuildNumber -ge 26100)

$cs = Get-CimInstance Win32_ComputerSystem
$r.domainjoined = [int]$cs.PartOfDomain
$r.domain = $cs.Domain
$r.fqdn = [System.Net.Dns]::GetHostEntry('').HostName

# Rola RD Session Host
if ($r.isserver -eq 1) {
    $f = Get-WindowsFeature -Name RDS-RD-Server
    $r.rdsh = [int]($f -and $f.Installed)
} else { $r.rdsh = -1 }

# WSL a virtualizácia
$wslFeature = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Windows-Subsystem-Linux
$vmpFeature = Get-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform
$r.wsl = [int]($wslFeature.State -eq 'Enabled' -and $vmpFeature.State -eq 'Enabled')
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$r.virt = [int]($cs.HypervisorPresent -or $cpu.VirtualizationFirmwareEnabled)

# Port 443
$p = Get-NetTCPConnection -LocalPort 443 -State Listen
$r.port443free = [int](-not $p)
if ($p) { $r.port443owner = (Get-Process -Id ($p | Select-Object -First 1).OwningProcess).ProcessName }

# Existujúca inštalácia
$r.serviceexists = [int]([bool](Get-Service -Name RsxPortal))

$lines = $r.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }
[System.IO.File]::WriteAllLines($Out, [string[]]$lines, (New-Object System.Text.UTF8Encoding($false)))
