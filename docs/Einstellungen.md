# Einstellungs-Tab (Zahnrad)

Seit Brando 2.01. Eintrag „Einstellungen“ mit Zahnrad unten in der Navigationsleiste (`Views/SettingsPage.xaml`).
Die Seite hat kein eigenes ViewModel: sie bindet an dieselben Instanzen wie die Aufnahmeseite (`RecordViewModel`)
und die Recordings-Seite (`RecordingsViewModel`). Jede Änderung wirkt sofort und wird wie bisher gespeichert
(`record-settings.json`, `sharing-settings.json` in `%LOCALAPPDATA%\MediaRecorder`).

## Aufbau

1. **App-Info:** Name, Version (`Version.props`), Erstellungsdatum des Builds, Ersteller.
   - Ersteller = `MrAuthor` in `Version.props`.
   - Erstellungsdatum = `MrBuildDate`, beim Build in `Directory.Build.props` gesetzt (Ortszeit des Build-Rechners).
2. **Video-Input:** Gerät, Format, Kompatibilitätsmodus. Daneben **RT-Plugin: LUT** (.cube wählen, ein/aus, entfernen).
3. **Audio-Input:** Gerät, Input-Gain, Lift. Daneben **RT-Plugin: Kompressor** (ein/aus, Threshold, Ratio, Reduktion).
4. **Aufnahmeformat:** Container, Video-/Audiocodec, Bitraten.
5. **Speicherorte:** Rohdateien (Aufnahmeordner, Dateiname, freier Platz) und fertige Recordings
   (eigener Ordner oder „Standard“ = Unterordner `Recordings` im Aufnahmeordner).
6. **Webserver:** Ein/Aus, Adresse, Port, Link, Firewall freigeben.

## Während der Aufnahme

Gesperrt: Geräte, Format, Kompatibilitätsmodus, Codec, Speicherorte. Bedienbar: LUT, Input-Gain, Kompressor, Lift, Webserver.

## Was auf den anderen Seiten bleibt

- **Aufnahme:** Vorschau, VU-Meter, Transportleiste und ein Schnellzugriff: Video- und Audiogerät, LUT ein/aus,
  Input-Gain, Kompressor ein/aus, Lift, Kurzfassung von Format und Ziel. Zahnrad und „Ändern…“ öffnen den Einstellungs-Tab.
- **Recordings:** Server ein/aus, Link, QR-Codes, Firewall-Hinweis, Knopf „Server-Einstellungen“.
