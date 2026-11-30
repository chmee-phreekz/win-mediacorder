<#
  Installiert Media Recorder auf einem anderen Rechner.
  Diese Datei zusammen mit der .msix und der .cer in einen Ordner legen und als Administrator ausführen:
    powershell -ExecutionPolicy Bypass -File Install-MediaRecorder.ps1

  1. Importiert das Zertifikat nach „Vertrauenswürdige Personen“ (Lokaler Computer), nur einmal nötig.
  2. Installiert das MSIX-Paket für den angemeldeten Benutzer.
  3. Stellt sicher, dass die .NET-8-Laufzeit (x64) installiert ist. Die App bringt .NET seit Agora 1.64 nicht mehr
     selbst mit, damit App und Effekte (Kompressor, LUT) dieselbe Laufzeit nutzen. Fehlt sie, wird sie per winget installiert.
  4. Gibt in der Windows-Firewall den Port des Download-Servers (Seite „Recordings“, Standard 8090) frei,
     nur für Geräte aus dem lokalen Subnetz. Anderer Port: -DownloadPort 8091. In der App geht das auch
     über „Firewall freigeben …“ (z. B. nach einem Portwechsel).
#>
param([int]$DownloadPort = 8090)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot

$cer  = Get-ChildItem -Path $here -Filter *.cer  | Select-Object -First 1
$msix = Get-ChildItem -Path $here -Filter *.msix | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $cer)  { throw "Keine .cer-Datei in $here gefunden." }
if (-not $msix) { throw "Keine .msix-Datei in $here gefunden." }

Import-Certificate -FilePath $cer.FullName -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null
Write-Host "Zertifikat importiert: $($cer.Name)"

Add-AppxPackage -Path $msix.FullName -ForceApplicationShutdown
Write-Host "Installiert: $($msix.Name). Media Recorder ist jetzt im Startmenü."

# 3. .NET-8-Laufzeit (Pflicht seit Agora 1.64, ohne sie startet die App nicht)
function Test-Net8 {
    $netDir = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.NETCore.App"
    return @(Get-ChildItem -Path $netDir -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "8.*" })
}
$net8 = Test-Net8
if ($net8.Count -gt 0) {
    Write-Host ".NET-8-Laufzeit vorhanden: $($net8[-1].Name)"
} else {
    Write-Host ""
    Write-Host "Die .NET-8-Laufzeit (x64) fehlt, ohne sie startet Media Recorder nicht. Installiere sie per winget ..."
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        winget install --id Microsoft.DotNet.Runtime.8 --exact --architecture x64 --silent --accept-package-agreements --accept-source-agreements
    }
    if ((Test-Net8).Count -eq 0) {
        Write-Host "Bitte von https://dotnet.microsoft.com/download/dotnet/8.0 die „.NET Runtime 8“ (x64) installieren." -ForegroundColor Yellow
    } else {
        Write-Host ".NET-8-Laufzeit installiert."
    }
}

# 4. Firewall für den Download-Server der Recordings-Seite (nur lokales Subnetz)
try {
    $group = "Media Recorder"
    Get-NetFirewallRule -Group $group -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName "Media Recorder Download-Server (TCP $DownloadPort)" -Group $group -Direction Inbound `
        -Action Allow -Protocol TCP -LocalPort $DownloadPort -RemoteAddress LocalSubnet -Profile Any | Out-Null
    $pkg = Get-AppxPackage -Name "MediaRecorder.App" | Sort-Object Version -Descending | Select-Object -First 1
    if ($pkg) {
        $exe = Join-Path $pkg.InstallLocation "MediaRecorder.exe"
        New-NetFirewallRule -DisplayName "Media Recorder Download-Server (App, TCP $DownloadPort)" -Group $group -Direction Inbound `
            -Action Allow -Program $exe -Protocol TCP -LocalPort $DownloadPort -RemoteAddress LocalSubnet -Profile Any | Out-Null
    }
    Write-Host "Firewall: Port $DownloadPort für den Download-Server freigegeben (nur lokales Subnetz)."
} catch {
    Write-Host "Firewall-Regel konnte nicht angelegt werden: $($_.Exception.Message). In der App unter Recordings > „Firewall freigeben …“ nachholen." -ForegroundColor Yellow
}
