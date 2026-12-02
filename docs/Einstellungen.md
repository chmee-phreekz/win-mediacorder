# Einstellungs-Tab (Zahnrad)

Seit Brando 2.01, seit 2.07 als normaler Eintrag „Einstellungen“ mit Zahnrad in der linken Navigationsliste unter Aufnahme, Schnitt und Recordings (`Views/SettingsPage.xaml`).
Die Seite hat kein eigenes ViewModel: sie bindet an dieselben Instanzen wie die Aufnahmeseite (`RecordViewModel`)
und die Recordings-Seite (`RecordingsViewModel`), für den Bild-Schnellzugriff an `QuickImagesViewModel` der Schnittseite. Jede Änderung wirkt sofort und wird wie bisher gespeichert
(`record-settings.json`, `sharing-settings.json`, `edit-settings.json` in `%LOCALAPPDATA%\MediaRecorder`).

## Aufbau

1. **App-Info:** Name, Version (`Version.props`), Erstellungsdatum des Builds, Ersteller.
   - Ersteller = `MrAuthor` in `Version.props`.
   - Erstellungsdatum = `MrBuildDate`, beim Build in `Directory.Build.props` gesetzt (Ortszeit des Build-Rechners).
2. **Video-Input:** Gerät, Format, Kompatibilitätsmodus. Daneben **RT-Plugin: LUT** (.cube wählen, ein/aus, entfernen, Audioverzögerung 0–10 Frames, nur bei aktiver LUT; siehe `docs/Aufnahmeseite.md`).
3. **Audio-Input:** Gerät, Input-Gain, Lift. Daneben **RT-Plugin: Kompressor** (ein/aus, Threshold, Ratio, Reduktion).
4. **Aufnahmeformat:** Container, Video-/Audiocodec, Bitraten.
5. **Speicherorte:** Rohdateien (Aufnahmeordner, Dateiname, freier Platz) und fertige Recordings
   (eigener Ordner oder „Standard“ = Unterordner `Recordings` im Aufnahmeordner).
   Dateiname-Platzhalter: `{date}`, `{time}`, `{device}`, `{project}` (Projektname von der Aufnahmeseite).
6. **Schnitt:** Ordner für den Bild-Schnellzugriff (Wählen, Aktualisieren, Entfernen, Ordner öffnen) und welche Bilder
   gerade belegt sind. Gespeichert in `edit-settings.json`. Siehe `docs/Schnittseite.md`.
7. **Webserver:** Ein/Aus, Adresse, Port, Link, Firewall freigeben.

## Während der Aufnahme

Gesperrt: Projektname, Geräte, Format, Kompatibilitätsmodus, Codec, Speicherorte. Bedienbar: LUT (ohne Audioverzögerung), Input-Gain, Kompressor, Lift, Webserver.

## Was auf den anderen Seiten bleibt

- **Aufnahme:** Vorschau, VU-Meter, Transportleiste und ein Schnellzugriff: Video- und Audiogerät, LUT ein/aus,
  Input-Gain, Kompressor ein/aus, Lift, Kurzfassung von Format und Ziel. Zahnrad und „Ändern…“ öffnen den Einstellungs-Tab.
- **Recordings:** Server ein/aus, Link, QR-Codes, Firewall-Hinweis, Knopf „Server-Einstellungen“.

## Formate testen (ab Brando 2.03)

Unter „Video-Input“ probiert **Formate testen** jede Auflösung und Bildrate des gewählten Videogeräts einzeln aus.

- Jeder Test läuft in einem eigenen Prozess (`MediaRecorder.App.exe --probe-format <Gerät> <Format> <Bericht>`).
  Stürzt dabei Treiber, Kameradienst oder Media Foundation ab, endet nur dieser Testprozess, nie die App.
- Zuerst fragt ein Testprozess die Formate des Geräts ab. Danach pro Format: Gerät öffnen, Format setzen, 3 s lang
  Bilder zählen und die Bildrate messen, 3 s Testaufnahme (H.264, ohne Ton). Höchstens 30 s pro Format.
- Ein Format gilt als gut bei mindestens 5 Bildern, mindestens der halben angegebenen Bildrate und einer nicht
  leeren Testaufnahme. Jede Zeile steht mit Grund in der Liste und im Protokoll („Formattest ✓/✗ …“).
- Das Ergebnis wird pro Gerät gespeichert (`TestedVideoFormats` in `record-settings.json`). Danach bietet die App für
  dieses Gerät nur noch die funktionierenden Formate an und läuft nie in einem Standardformat, das durchgefallen ist.
  „Testergebnis verwerfen“ bietet wieder alle Formate an.
- Während des Tests sind Vorschau und Aufnahme aus; „Abbrechen“ beendet den laufenden Testprozess, das alte Ergebnis
  bleibt dann unverändert.

Nach einem Absturz beim Kamerazugriff öffnet die App das Gerät beim nächsten Start nicht mehr automatisch. So
erreicht man „Formate testen“ in jedem Fall. Geöffnet wird es mit „Geräte neu suchen“, durch Wahl eines Geräts oder
nach dem Test.
