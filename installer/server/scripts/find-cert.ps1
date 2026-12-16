# Vyhľadanie dôveryhodného HTTPS certifikátu servera v LocalMachine\My (napr. ten, ktorý používa RD Web).
# Podmienky: súkromný kľúč, platnosť aspoň 7 dní, účel Server Authentication, meno sedí na HostName,
# nie je self-signed a reťaz končí v dôveryhodnej koreňovej CA tohto servera (bez kontroly CRL).

function Test-CertName([System.Security.Cryptography.X509Certificates.X509Certificate2] $Cert, [string] $HostName) {
    # DnsNameList dopĺňa poskytovateľ Cert: (SAN aj CN, nezávisle od jazyka Windows)
    $names = @($Cert.DnsNameList | ForEach-Object { $_.Unicode })
    if ($names.Count -eq 0) { $names += $Cert.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::DnsName, $false) }
    foreach ($n in $names) {
        if (-not $n) { continue }
        if ($n -ieq $HostName) { return $true }
        if ($n.StartsWith('*.') -and $HostName.Contains('.') -and ($HostName.Substring($HostName.IndexOf('.')) -ieq $n.Substring(1))) { return $true }
    }
    return $false
}

function Find-TrustedServerCert([string] $HostName) {
    $now = Get-Date
    $candidates = Get-ChildItem Cert:\LocalMachine\My | Where-Object {
        $_.HasPrivateKey -and $_.NotBefore -lt $now -and $_.NotAfter -gt $now.AddDays(7) -and
        $_.Subject -ne $_.Issuer -and $_.FriendlyName -ne 'RSX Portal (self-signed)'
    }
    $ok = foreach ($c in $candidates) {
        $eku = $c.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' }
        if ($eku -and -not ($eku.EnhancedKeyUsages | Where-Object Value -eq '1.3.6.1.5.5.7.3.1')) { continue }
        if (-not (Test-CertName $c $HostName)) { continue }
        $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain($true)
        $chain.ChainPolicy.RevocationMode = 'NoCheck'
        if ($chain.Build($c)) { $c }
        $chain.Dispose()
    }
    return $ok | Sort-Object NotAfter -Descending | Select-Object -First 1
}
