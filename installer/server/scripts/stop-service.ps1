# Zastaví službu pred aktualizáciou súborov.
$s = Get-Service RsxPortal -ErrorAction SilentlyContinue
if ($s -and $s.Status -ne 'Stopped') {
    Stop-Service RsxPortal -Force
    $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}
# Ukončíme len naše procesy podľa cesty (nikdy podľa všeobecného názvu).
