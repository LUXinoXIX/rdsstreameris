# Konfigurácia RSX Portálu: config.json, certifikát, Windows služba, firewall.
param([Parameter(Mandatory)] [string] $ParamsFile)
. (Join-Path $PSScriptRoot 'common.ps1')
$P = Read-Params $ParamsFile
Write-Log "=== Konfigurácia portálu (verzia $($P.Version)) ==="

# Dáta a práva (len SYSTEM a Administrators)
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
& icacls.exe $DataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" | Out-Null

# Záloha databázy pred aktualizáciou
$db = Join-Path $DataDir 'portal.db'
if (Test-Path $db) {
    $bk = Join-Path $DataDir 'backup'
    New-Item -ItemType Directory -Force -Path $bk | Out-Null
    $target = Join-Path $bk ("portal-pred-aktualizaciou-{0:yyyyMMdd-HHmmss}.db" -f (Get-Date))
    Copy-Item $db $target -Force
    Write-Log "Záloha databázy: $target"
}

# Existujúca konfigurácia (zachováme neznáme kľúče)
$configPath = Join-Path $DataDir 'config.json'
$config = if (Test-Path $configPath) { Get-Content -Raw -Encoding UTF8 $configPath | ConvertFrom-Json } else { [pscustomobject]@{} }
if (-not $config.PSObject.Properties['Portal']) { $config | Add-Member -NotePropertyName Portal -NotePropertyValue ([pscustomobject]@{}) }
function Set-Prop($obj, [string] $name, $value) {
    if ($obj.PSObject.Properties[$name]) { $obj.$name = $value } else { $obj | Add-Member -NotePropertyName $name -NotePropertyValue $value }
}

# Certifikát
$thumb = $null
if ($P.CertMode -eq 'auto') {
    . (Join-Path $PSScriptRoot 'find-cert.ps1')
    $tc = Find-TrustedServerCert $P.HostName
    if ($tc) {
        $thumb = $tc.Thumbprint
        Write-Log "Automaticky zvolený certifikát $thumb ($($tc.Subject), vydal $($tc.Issuer), do $($tc.NotAfter))"
    } else {
        Write-Log "UPOZORNENIE: dôveryhodný certifikát pre $($P.HostName) sa nenašiel – použije sa dočasný self-signed"
    }
}
if (-not $thumb) { switch ($P.CertMode) {
    'thumbprint' {
        $thumb = ($P.Thumbprint -replace '\s', '').ToUpper()
        if (-not (Get-ChildItem Cert:\LocalMachine\My | Where-Object Thumbprint -eq $thumb)) { throw "Certifikát $thumb sa v LocalMachine\My nenašiel." }
    }
    'pfx' {
        $pwd = ConvertTo-SecureString -String $P.PfxPassword -AsPlainText -Force
        $cert = Import-PfxCertificate -FilePath $P.PfxPath -CertStoreLocation Cert:\LocalMachine\My -Password $pwd -Exportable:$false
        $thumb = $cert.Thumbprint
        Write-Log "Importovaný PFX certifikát $thumb"
    }
    default {
        $existing = $config.Portal.PSObject.Properties['CertificateThumbprint']
        if ($existing -and (Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $existing.Value -and $_.FriendlyName -eq 'RSX Portal (self-signed)' -and $_.NotAfter -gt (Get-Date).AddDays(30) })) {
            $thumb = $existing.Value
            Write-Log "Používam existujúci self-signed certifikát $thumb"
        } else {
            $names = @($P.HostName, $env:COMPUTERNAME) | Select-Object -Unique
            $cert = New-SelfSignedCertificate -DnsName $names -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(3) `
                -FriendlyName 'RSX Portal (self-signed)' -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy NonExportable
            $thumb = $cert.Thumbprint
            Write-Log "Vytvorený self-signed certifikát $thumb pre $($names -join ', ')"
        }
    }
} }

# config.json
$portUrl = if ([int]$P.Port -eq 443) { 'https://*:443' } else { "https://*:$($P.Port)" }
Set-Prop $config 'Urls' $portUrl
$pc = $config.Portal
Set-Prop $pc 'AuthProvider' $P.AuthProvider
Set-Prop $pc 'AdminGroups' @($P.AdminGroups -split '[,;]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($P.DefaultDomain) { Set-Prop $pc 'DefaultDomain' $P.DefaultDomain }
Set-Prop $pc 'CertificateThumbprint' $thumb
if ($P.AuthProvider -eq 'Ldap') {
    Set-Prop $pc 'Ldap' ([pscustomobject]@{ Server = $P.LdapServer; Port = 636; UseSsl = $true; BaseDn = $P.LdapBaseDn; UpnSuffix = $P.LdapUpnSuffix })
}
$initial = [pscustomobject]@{
    RdpHost   = $P.RdpHost
    RdpDomain = $P.DefaultDomain
}
Set-Prop $pc 'InitialSystem' $initial
[System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
Write-Log "Zapísaný $configPath"

# Pozn.: InitialSystem portál použije len pri prvom spustení; neskôr sa RDP nastavenia menia v admine (Systém).

# Windows služba
$exe = Join-Path $P.InstallDir 'portal\RsxPortal.exe'
$svc = Get-Service -Name RsxPortal -ErrorAction SilentlyContinue
if (-not $svc) {
    & sc.exe create RsxPortal binPath= "`"$exe`"" start= delayed-auto DisplayName= "RSX Portál" | Out-Null
    & sc.exe description RsxPortal "Webový portál na spúšťanie RemoteApp aplikácií v prehliadači (RSX)." | Out-Null
    Write-Log "Vytvorená služba RsxPortal"
} else {
    & sc.exe config RsxPortal binPath= "`"$exe`"" start= delayed-auto | Out-Null
}
& sc.exe failure RsxPortal reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null

# Firewall
Get-NetFirewallRule -Group 'RSX Portal' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if ($P.Firewall) {
    New-NetFirewallRule -DisplayName "RSX Portál HTTPS ($($P.Port))" -Group 'RSX Portal' -Direction Inbound -Protocol TCP -LocalPort ([int]$P.Port) -Action Allow -Profile Any | Out-Null
    Write-Log "Firewall: povolený TCP $($P.Port) dnu"
}

Start-Service RsxPortal
if (Wait-Port 'localhost' ([int]$P.Port) 60) { Write-Log "Portál beží na porte $($P.Port)" }
else { Write-Log "UPOZORNENIE: portál neodpovedá na porte $($P.Port) – pozrite Prehliadač udalostí (Application, zdroj RsxPortal)" ; exit 2 }
exit 0
