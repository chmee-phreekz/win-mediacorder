<#
  Installiert Media Recorder auf einem anderen Rechner.
  Diese Datei zusammen mit der .msix und der .cer in einen Ordner legen und als Administrator ausführen:
    powershell -ExecutionPolicy Bypass -File Install-MediaRecorder.ps1

  1. Importiert das Zertifikat nach „Vertrauenswürdige Personen“ (Lokaler Computer), nur einmal nötig.
  2. Installiert das MSIX-Paket für den angemeldeten Benutzer.
  3. Prüft, ob die .NET-8-Laufzeit (x64) installiert ist. Die App selbst bringt .NET mit, die Effekte
     (Kompressor, LUT, Blenden) laufen aber über WinRT.Host.dll, und das sucht eine installierte Laufzeit.
     Fehlt sie, bietet das Skript die Installation per winget an.
#>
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

# 3. .NET-8-Laufzeit für die Effekte
$netDir = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.NETCore.App"
$net8 = @(Get-ChildItem -Path $netDir -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "8.*" })
if ($net8.Count -gt 0) {
    Write-Host ".NET-8-Laufzeit vorhanden: $($net8[-1].Name)"
} else {
    Write-Host ""
    Write-Host "Die .NET-8-Laufzeit (x64) fehlt. Ohne sie wirken Kompressor und LUT nicht auf die Aufnahme (die App läuft trotzdem)."
    $answer = Read-Host "Jetzt per winget installieren? (J/N)"
    if ($answer -match '^[JjYy]') {
        if (Get-Command winget -ErrorAction SilentlyContinue) {
            winget install --id Microsoft.DotNet.Runtime.8 --exact --architecture x64 --silent --accept-package-agreements --accept-source-agreements
        } else {
            Write-Host "winget nicht gefunden. Bitte von https://dotnet.microsoft.com/download/dotnet/8.0 die „.NET Runtime 8“ (x64) installieren."
        }
    }
}
