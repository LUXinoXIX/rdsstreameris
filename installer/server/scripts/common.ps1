# Spoločné funkcie pre inštalačné skripty RSX Portálu.
$ErrorActionPreference = 'Stop'
$script:DataDir = Join-Path $env:ProgramData 'RsxPortal'
$script:LogDir = Join-Path $script:DataDir 'logs'
New-Item -ItemType Directory -Force -Path $script:LogDir | Out-Null

function Write-Log([string] $Message) {
    $line = "{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $Message
    Add-Content -Path (Join-Path $script:LogDir 'install.log') -Value $line -Encoding UTF8
    Write-Host $line
}

function Read-Params([string] $Path) {
    $json = Get-Content -Raw -Encoding UTF8 -Path $Path
    return $json | ConvertFrom-Json
}

function Wait-Port([string] $HostName, [int] $Port, [int] $Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $c = New-Object System.Net.Sockets.TcpClient
            $iar = $c.BeginConnect($HostName, $Port, $null, $null)
            if ($iar.AsyncWaitHandle.WaitOne(1000) -and $c.Connected) { $c.Close(); return $true }
            $c.Close()
        } catch { }
        Start-Sleep -Seconds 2
    }
    return $false
}
