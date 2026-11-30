# Veröffentlichen (MSIX für andere Rechner)

Das Profil `src/MediaRecorder.App/Properties/PublishProfiles/MSIX-win-x64.pubxml` erzeugt ein **Sideload-MSIX für x64**,
mit dem Windows App SDK im Paket. **.NET 8 ist seit Agora 1.64 nicht mehr im Paket**: Der Zielrechner braucht die
.NET-8-Laufzeit (x64), `Install-MediaRecorder.ps1` installiert sie bei Bedarf per winget.

## Paket bauen (ein Klick)

1. `Build-Msix.cmd` in der Repo-Wurzel doppelklicken.
2. Beim ersten Mal erzeugt das Skript ein Signaturzertifikat unter `certs\` (siehe unten).
3. Ergebnis: `AppPackages\MediaRecorder.App_<Version>_x64_Test\` mit `.msix`, `.cer` und `Install-MediaRecorder.ps1`.
   Der Ordner öffnet sich am Ende im Explorer.

Das Skript nutzt MSBuild aus Visual Studio (`tools\Build-Msix.ps1`). Ohne Skript:

```
msbuild src\MediaRecorder.App\MediaRecorder.App.csproj /restore /p:Configuration=Release /p:Platform=x64 /p:PublishProfile=MSIX-win-x64
```

## Zertifikat

Windows installiert nur signierte MSIX-Pakete, deren Zertifikat der Rechner vertraut.

- `tools\New-SigningCertificate.ps1` erzeugt ein selbstsigniertes Zertifikat mit dem Namen `CN=MediaRecorder Dev`.
  Er muss exakt dem `Publisher` in `Package.appxmanifest` entsprechen.
- `certs\MediaRecorder.pfx` ist der private Schlüssel zum Signieren. **Nicht weitergeben**, er liegt bewusst nicht im Git
  (`.gitignore`). Das Passwort `MediaRecorder` steht im Profil; es schützt nur dieses Entwicklerzertifikat.
- `certs\MediaRecorder.cer` ist der öffentliche Teil und kommt auf die Zielrechner.
- Signiert wird per Fingerabdruck aus „Eigene Zertifikate“ (CurrentUser\My). `Build-Msix.ps1` importiert die `.pfx`
  dort bei Bedarf und prüft am Ende, ob das Paket wirklich signiert ist. Hintergrund: Liest das Paketierungs-Tool die
  `.pfx` direkt, scheitert es an mit AES256 exportierten Dateien (Warnungen APPX0105/APPX0107, Paket unsigniert).
- Wer das Zertifikat verliert, erzeugt mit `-Force` ein neues. Zielrechner brauchen dann einmal die neue `.cer`.
- Für eine Verteilung an Fremde besser ein gekauftes Code-Signing-Zertifikat verwenden und `Publisher` sowie
  `PackageCertificateKeyFile`/`PackageCertificatePassword` im Profil anpassen.

## Auf einem anderen Rechner installieren

1. Den Ordner `MediaRecorder.App_<Version>_x64_Test` auf den Zielrechner kopieren.
2. `Install-MediaRecorder.ps1` per Rechtsklick > „Mit PowerShell ausführen“ **als Administrator** starten.
   Es importiert die `.cer` nach „Lokaler Computer > Vertrauenswürdige Personen“ (nur beim ersten Mal nötig)
   und installiert das Paket.
3. Alternativ von Hand: `.cer` doppelklicken > Zertifikat installieren > Lokaler Computer >
   „Vertrauenswürdige Personen“, danach die `.msix` doppelklicken.

**Warum framework-abhängig:** Die eigenen Effekte (Kompressor, LUT, Blenden und Toneffekte im Schnitt) lädt
Media Foundation über `WinRT.Host.dll`, und das startet .NET immer aus der *installierten* Laufzeit. War die App
self-contained, liefen zwei .NET-Laufzeiten im selben Prozess, und das Einbinden der LUT stürzte mit
`MissingMethodException … IWinRTObject.get_QueryInterfaceCache` ab (Agora 1.61–1.63). Framework-abhängig nutzen
App und Effekte dieselbe Laufzeit.

Der Entwicklermodus ist auf dem Zielrechner **nicht** nötig. Updates: neues Paket genauso installieren,
Einstellungen bleiben erhalten.

## Version

Die Paketversion (`Identity Version` in `Package.appxmanifest`) folgt der Subversion aus `Version.props`
(1.52 → 1.52.0.0). Windows aktualisiert ein installiertes Paket nur mit einer höheren Version.
Der Build warnt, wenn beide nicht zusammenpassen.

## Build-Warnung CS8785 (MediaRecorder.Effects)

„Generator 'SourceGenerator' failed … Win32Exception 'Incorrect function'“ heißt: `cswinrt.exe` ist mit Code 1
abgebrochen. Dann fehlt der Effekt-Komponente der WinRT-Code samt Aktivierungsfabrik, und kein Effekt lässt sich
aktivieren (0x80040150). Seit Agora 1.61 nimmt der Build die Windows-Metadaten aus dem NuGet-Paket statt aus einem
installierten Windows SDK der Version 10.0.19041. Tritt die Warnung trotzdem auf, steht die Ausgabe von
`cswinrt.exe` in `src\MediaRecorder.Effects\obj\x64\Release\net8.0-windows10.0.19041.0\Generated Files\log.txt`.
