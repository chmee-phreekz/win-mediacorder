<#
  Baut das Sideload-MSIX (x64, .NET framework-abhängig, Windows App SDK im Paket) mit dem Profil MSIX-win-x64.
  Aufruf aus beliebigem Ordner (keine Adminrechte nötig), oder Doppelklick auf Build-Msix.cmd:
    powershell -ExecutionPolicy Bypass -File tools\Build-Msix.ps1

  Ergebnis: AppPackages\MediaRecorder.App_<Version>_x64_Test\ mit .msix, .cer und Install-MediaRecorder.ps1.
#>
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repo "src\MediaRecorder.App\MediaRecorder.App.csproj"

# 1. Signaturzertifikat (einmalig)
if (-not (Test-Path (Join-Path $repo "certs\MediaRecorder.pfx"))) {
    & (Join-Path $PSScriptRoot "New-SigningCertificate.ps1")
}

# 1b. Zertifikat im Speicher "Eigene Zertifikate" (CurrentUser\My) bereitstellen und per Fingerabdruck signieren.
#     Die .pfx direkt scheitert, wenn Windows sie mit AES256 exportiert hat (APPX0105/APPX0107, Paket unsigniert).
$pfxPath = Join-Path $repo "certs\MediaRecorder.pfx"
$cerPath = Join-Path $repo "certs\MediaRecorder.cer"
$publicCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cerPath
$thumb = $publicCert.Thumbprint
$signing = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq $thumb -and $_.HasPrivateKey }
if (-not $signing) {
    Write-Host "Importiere Signaturzertifikat nach Eigene Zertifikate (CurrentUser\My) ..."
    $pw = ConvertTo-SecureString -String "MediaRecorder" -Force -AsPlainText
    Import-PfxCertificate -FilePath $pfxPath -CertStoreLocation Cert:\CurrentUser\My -Password $pw | Out-Null
}
Write-Host "Signaturzertifikat: $thumb"

# 2. MSBuild von Visual Studio suchen (dotnet build kann das MSIX nicht zuverlässig erzeugen)
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe nicht gefunden. Ist Visual Studio installiert?" }
$msbuild = & $vswhere -latest -prerelease -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild.exe nicht gefunden." }
Write-Host "MSBuild: $msbuild"

# 3. Bauen und paketieren
& $msbuild $proj /restore /m /nologo /v:minimal `
    /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 `
    /p:PublishProfile=MSIX-win-x64 /p:PackageCertificateThumbprint=$thumb
if ($LASTEXITCODE -ne 0) { throw "Build fehlgeschlagen (Exitcode $LASTEXITCODE)." }

# 4. Installationshilfe neben das Paket legen
$out = Get-ChildItem -Path (Join-Path $repo "AppPackages") -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Copy-Item (Join-Path $PSScriptRoot "Install-MediaRecorder.ps1") $out.FullName -Force

# 5. Signatur prüfen: ein unsigniertes Paket lässt sich auf anderen Rechnern nicht installieren.
$msix = Get-ChildItem $out.FullName -Filter *.msix | Select-Object -First 1
$sig = Get-AuthenticodeSignature $msix.FullName
if ($sig.SignerCertificate -eq $null -or $sig.SignerCertificate.Thumbprint -ne $thumb) {
    throw "Das Paket $($msix.Name) ist nicht mit dem MediaRecorder-Zertifikat signiert (Status: $($sig.Status))."
}
Write-Host "Signatur ok: $($sig.SignerCertificate.Subject)"
if (-not (Get-ChildItem $out.FullName -Filter *.cer)) {
    Copy-Item (Join-Path $repo "certs\MediaRecorder.cer") $out.FullName -Force
}
Write-Host ""
Write-Host "Fertig: $($out.FullName)"
Write-Host "Diesen Ordner auf den Zielrechner kopieren und dort Install-MediaRecorder.ps1 als Administrator ausführen."
explorer.exe $out.FullName
