# MediaRecorder für Windows

**Aktuelle Version: Brando 2.12**

WinUI-3-Anwendung (C#, Dark Mode) zum Aufnehmen und einfachen Schneiden von Video.

- **Aufnahme:** wählbarer Video-Input (USB, Webcam, Grabber) und Audio-Input (Soundkarte, USB), Codec und Bitrate einstellbar. Basis: Windows `MediaCapture` (Media Foundation).
- **Recordings:** Liste der fertigen Schnitte (Ordner `Recordings` im Aufnahmeordner oder eigener Ordner) mit Name, Datum, Zeit, Länge und Bitrate. Eingebauter Download-Server fürs Intranet, je Datei ein QR-Code mit dem Download-Link fürs Smartphone. Siehe `docs/Recordings.md`.
- **Einstellungen (Zahnrad):** App-Info (Version, Erstellungsdatum, Ersteller), Video- und Audio-Input mit RT-Plugins (LUT mit Audioverzögerung, Input-Gain, Kompressor, Lift), Aufnahmeformat, Speicherorte für Rohdateien und fertige Recordings, Webserver. Siehe `docs/Einstellungen.md`.
- **Schnitt:** Timeline mit V1, V2 und Audiospur A1, Effekte per Drag-and-drop (Blenden, LUT, Tonoptimierung), Bild-Schnellzugriff (drei Bilder aus einem Ordner), mit Vorschau, Teilen/Ausschneiden, Import in korrektem Seitenverhältnis, Export mit Codec-Einstellungen. Basis: WinRT `MediaComposition`.

## Aufbau

- `src/MediaRecorder.App` – WinUI-3-Oberfläche (Windows App SDK, als MSIX-Paket)
- `src/MediaRecorder.Effects` – Kompressor, LUT und Clip-Effekte des Schnitts als Media-Foundation-Effekte (WinRT-Komponente, registriert in `Package.appxmanifest`)
- `src/MediaRecorder.Core` – plattformunabhängige Logik (net8.0)
- `tests/MediaRecorder.Core.Tests` – xUnit-Tests für Core
- `docs/` – Beschreibung der Aufnahme- und Schnittseite

## Bauen

Windows 10/11, Visual Studio 2022 oder 2026 mit Workload „Windows-Anwendungsentwicklung“ und .NET 8 SDK. Der C++-Workload ist nicht nötig (siehe `Directory.Build.targets`).
Windows-Einstellungen > System > Für Entwickler: **Entwicklermodus** einschalten. F5 installiert das MSIX-Paket lokal und startet es. `MediaRecorder.sln` öffnen und `MediaRecorder.App` starten.

Weitergabe an andere Rechner: `Build-Msix.cmd` doppelklicken, Details in `docs/Veroeffentlichen.md`.

Tests: `dotnet test tests/MediaRecorder.Core.Tests`

## Version

Zentral in `Version.props`: Hauptversion als Buchstabe mit Namen (A = Agora bis 1.67, B = Brando ab 2.00), Subversion bei jedem Push um 0.01 erhöhen. Mitziehen: `Identity Version` in `Package.appxmanifest` (2.00 → 2.0.0.0, 2.01 → 2.1.0.0, ohne führende Nullen) und „Aktuelle Version“ oben in dieser README.
Angezeigt in der Titelleiste, z.B. „Media Recorder · Brando 2.00“.
