# Aufnahmeseite (Version 1)

## Aufbau
- `Views/RecordPage.xaml` – Vorschau links (immer seitenrichtig, größtmöglich), VU-Meter, rechts ein Schnellzugriff (Video-/Audiogerät, LUT ein/aus, Input-Gain, Kompressor ein/aus, Lift, Kurzfassung von Format und Ziel), Transportleiste unten (Aufnahme-Knopf gestoppt matt-dunkelblau, während der Aufnahme sattrot, ohne Blinken; seit Brando 2.10).
- Alle übrigen Aufnahme-Einstellungen (Format, Kompatibilitätsmodus, LUT-Datei, Kompressor-Regler, Codec, Speicherorte) stehen seit Brando 2.01 im Einstellungs-Tab, siehe `docs/Einstellungen.md`.
- `ViewModels/RecordViewModel.cs` – Gerätewahl, Formate, Codec/Bitrate, Ziel, Zeit- und Dateigrößenanzeige.
- `Services/Recording/MediaCaptureRecordingBackend.cs` – Windows MediaCapture (Media Foundation), Hardware-Encoder wo vorhanden.
- `Services/Recording/CaptureDeviceService.cs` – Geräteliste und An-/Abstecken (DeviceWatcher).
- `Services/Recording/RecordingSettingsStore.cs` – letzte Einstellungen in `%LOCALAPPDATA%\MediaRecorder\record-settings.json`.
- Core: `Devices/CaptureDeviceInfo.cs`, `Recording/RecordingOptions.cs`.

## Robustheit
- Alle Start/Stop/Pause-Aufrufe serialisiert, Doppelklicks harmlos.
- Gerät abgezogen oder Treiberfehler: Datei wird so weit möglich abgeschlossen, Meldung mit Pfad.
- Freier Speicher wird vor dem Start und alle 2 s geprüft; unter 512 MB wird sauber gestoppt.
- Bestehende Dateien werden nie überschrieben.
- Fenster schließen während der Aufnahme finalisiert die Datei zuerst.
- Codecs werden vor dem Start gegen die auf dem System vorhandenen Encoder geprüft (z.B. HEVC).

## Annahmen, auf echter Hardware zu prüfen
1. Vorschau und Aufnahme gleichzeitig vom selben Stream (Geräte ohne eigenen Vorschau-Stream).
2. FLAC/PCM im MP4 über MediaCapture (wird zur Laufzeit abgefangen, falls nicht unterstützt).
3. Grabber, die nur DirectShow und kein Media Foundation anbieten, erscheinen nicht in der Liste.
4. MP4 ist bei einem harten Absturz (Stromausfall) nicht wiederherstellbar; MediaCapture kann kein fragmentiertes MP4/MKV schreiben.

## Testen
Visual Studio 2022 (17.12+) mit Workload „Windows-Anwendungsentwicklung“, `MediaRecorder.sln` öffnen, Plattform x64, F5.
Windows-Einstellungen > Datenschutz > Kamera und Mikrofon: Zugriff für Desktop-Apps erlauben.

## Fehlerbehandlung und Protokoll
- Unbehandelte Fehler (UI, Tasks) werden abgefangen, im Dialog gemeldet und protokolliert; die App läuft weiter.
- Protokoll: `%LOCALAPPDATA%\MediaRecorder\logs\app-JJJJ-MM-TT.log`.
- Die Vorschau nutzt einen dauerhaften MediaPlayer, beim Gerätewechsel wird nur die Quelle getauscht
  (das Verwerfen eines angezeigten Players führte zum nativen Absturz 0xC000027B).
- Lässt sich ein Audiogerät nicht öffnen, läuft die Vorschau ohne Ton weiter, mit Hinweis.

## VU-Meter
- Rechts neben dem Videobild, Stereo, -60 … 0 dBFS. Balken = Spitzenpegel (schneller Anstieg, langsamer Abfall),
  dünne Linie = RMS, weiße Linie = gehaltene Spitze (1,5 s), rote Lampe oben = Übersteuerung (≥ -0,5 dBFS, 2 s).
- Misst über einen eigenen AudioGraph im geteilten Modus, unabhängig von der Aufnahme. Bei einem Fehler wird nur die Anzeige ausgeblendet.

## Seitenwechsel
- Beim Wechsel zur Schnittseite wird die Live-Vorschau vom Fenster gelöst und beim Zurückkehren neu verbunden.
  Eine laufende Aufnahme läuft dabei weiter.

## Kompressor
- Regler auf der Aufnahmeseite: Threshold (-60 … 0 dBFS), Ratio (1:1 … 20:1), Gain (-12 … +24 dB). Bleibt während der Aufnahme bedienbar.
- Attack, Release und Knie nur im Code: Konstanten `AttackMs`, `ReleaseMs`, `KneeDb` in `src/MediaRecorder.Core/Audio/Compressor.cs`.
- Wirkt auf die Aufnahme als Media-Foundation-Audioeffekt (`src/MediaRecorder.Effects`, WinRT-Komponente),
  registriert ohne Installation über `app.manifest` (activatableClass → WinRT.Host.dll).
- Das VU-Meter rechnet denselben Kompressor mit denselben Einstellungen und zeigt so sofort das komprimierte Signal
  sowie die aktuelle Pegelreduktion.
- Lässt sich der Effekt nicht einbinden, erscheint eine Warnung; die Aufnahme läuft dann unkomprimiert weiter.
- **Registrierung:** Media Foundation aktiviert eigene Effekte nur über eine echte Windows-Registrierung. Der Bereich
  HKLM\SOFTWARE\Microsoft\WindowsRuntime\ActivatableClassId ist auch für Administratoren gesperrt (gehört TrustedInstaller),
  deshalb läuft die App als MSIX-Paket: `Package.appxmanifest` registriert Kompressor und LUT (Extension
  `windows.activatableClass.inProcessServer`, WinRT.Host.dll). Voraussetzung ist der Windows-Entwicklermodus; F5 installiert
  das Paket. Der Registrieren-Knopf erscheint nur noch, wenn die App ohne Paket gestartet wird.

## LUT
- Karte „RT-Plugin: LUT“ im Einstellungs-Tab (ein/aus auch im Schnellzugriff der Aufnahmeseite): .cube-Datei wählen (3D, auch 1D), ein/aus, entfernen. Auch während der Aufnahme schaltbar. Wird gespeichert.
- **Aufnahme:** Video-Effekt `MediaRecorder.Effects.LutEffect` im Record-Stream von MediaCapture (NV12, CPU, mehrkernig,
  vorberechnete YUV-Tabellen; BT.709 ab 720p, sonst BT.601, begrenzter Bereich). Registrierung wie der Kompressor über das Paket.
- **Vorschau:** Bei aktiver LUT läuft die Vorschau über einen MediaFrameReader (BGRA8, max. 1280 px breit) mit derselben LUT,
  sonst über den MediaPlayer. Auf echter Hardware prüfen: Sieht die Vorschau doppelt „gegradet“ aus, wirkt der Effekt bereits
  auf den Vorschau-Stream; dann LUT nur noch an einer Stelle anwenden.
- Ist der Effekt nicht eingebunden, zeigt die Karte eine Warnung (mit Registrieren-Knopf); die LUT wirkt dann nur in der Vorschau.

### Audioverzögerung bei aktiver LUT (ab Brando 2.12)
- Mit aktiver LUT kommt das Bild in der Aufnahme später an als der Ton. Ausgleich: Regler „Audioverzögerung“ in der
  LUT-Karte des Einstellungs-Tabs, 0 bis 10 Frames, Standard 0. Gespeichert in `RecordingOptions.Lut.AudioDelayFrames`.
- Wirkt nur, wenn die LUT eingeschaltet, geladen und im Aufnahmepfad eingebunden ist. LUT aus = keine Verzögerung.
- Umrechnung über die Bildrate des aktuellen Aufnahmeformats (z. B. 3 Frames bei 25 fps = 120 ms; unbekannte Bildrate: 30 fps).
  Die Anzeige neben dem Regler zeigt Frames und Millisekunden.
- Umsetzung im Audioeffekt `CompressorEffect` (Ringpuffer `Core/Audio/AudioDelayLine`, nach dem Kompressor). Der Effekt wird
  dafür auch eingebunden, wenn Input-Gain, Kompressor und Lift aus sind. Am Anfang jeder Aufnahme steht entsprechend kurz Stille.
- Statisch: Während der Aufnahme ist der Regler gesperrt, und die Verzögerung bleibt bis zum Stopp fest, auch wenn die LUT
  währenddessen umgeschaltet wird (kein Sprung im Ton). Änderungen gelten ab der nächsten Aufnahme.
- Lässt sich der Audioeffekt nicht einbinden, wird mit unverzögertem Ton aufgenommen (nie ohne Ton) und die LUT-Karte zeigt
  einen Hinweis. Die Verzögerung steht beim Start jeder Aufnahme im Protokoll („Tonverzögerung … ms“).

## Robustheit bei Geräte- und Effektfehlern (ab Agora 1.60)

- Kompressor und LUT werden erst eingebunden, wenn sie eingeschaltet sind. Lässt sich ein Effekt nicht aktivieren,
  läuft die Aufnahme ohne ihn weiter; die Ursache steht einmal pro Start als „Effekt-Diagnose“ im Protokoll.
- Bringt ein Videoformat den Treiber oder den Windows-Kameradienst zum Absturz (z. B. „Der Remoteprozeduraufruf ist
  fehlgeschlagen“), öffnet die App das Gerät mit seinem Standardformat neu und wählt das Format in dieser Sitzung
  nicht mehr automatisch.
- `MediaCapture.Failed` wird pro Gerät nur einmal behandelt und außerhalb des Media-Foundation-Rückrufs aufgeräumt.

### Ab Agora 1.62

- Die Formatliste kommt weiterhin nur vom Gerät (`GetAvailableMediaStreamProperties`). Gespeichert und beim Start
  wiederhergestellt wird ein Format erst, wenn es 10 Sekunden ohne Gerätefehler lief.
- Ein Format, das Treiber oder Kameradienst abstürzen lässt, wird pro Gerät dauerhaft gemerkt
  (`BadVideoFormats` in den Einstellungen) und nie mehr automatisch gewählt.
- Fällt das Gerät in der Vorschau aus, öffnet die App es selbst neu: erst mit dem Standardformat, dann mit einem
  sparsamen Format (bis 1280 Pixel, 25–30 fps). Nach dem dritten Ausfall in Folge hört sie auf und sagt das.
- Ist ein Audiogerät gewählt, aber kein Ton verfügbar, startet die Aufnahme nicht. Fehlt nur der Kompressor,
  wird mit unbearbeitetem Ton aufgenommen und das angezeigt.

### Ab Agora 1.63: Absturzspuren und Kompatibilitätsmodus

- Jeder Schritt beim Kamerazugriff steht als „› Kamera: …“ im Protokoll und zusätzlich in `logs\session.marker`.
  Stürzt die App nativ ab, meldet der nächste Start „ACHTUNG: Der vorige Lauf endete unerwartet“ mit dem letzten
  Schritt und holt die Windows-Fehlerberichte (Ereignisprotokoll, Anwendung) zu MediaRecorder ins Protokoll.
- Abgefangene COM- und Laufzeitfehler (höchstens 200 pro Lauf) werden als „(abgefangen)“ mit Aufrufstapel protokolliert.
- Nach dem Öffnen stehen die Gerätedetails im Protokoll: Quellen, aktuelles Format, alle Formate.
- **Kompatibilitätsmodus** (Schalter unter „Eingänge“): Gerät wie die Windows-Kamera-App öffnen, also Standardformat,
  Puffer im Arbeitsspeicher, keine eigenen Effekte, keine Pegelanzeige. Schaltet sich automatisch ein, wenn der
  vorige Lauf beim Kamerazugriff abgestürzt ist.

### Ab Agora 1.65: Kompatibilitätsmodus sichtbar

- Solange der Kompatibilitätsmodus an ist, steht unter dem Schalter eine gelbe Leiste „Kompatibilitätsmodus aktiv“
  (ohne LUT, Kompressor und VU-Meter) mit dem Knopf „Ausschalten“.
- Hat die App ihn nach einem Absturz selbst eingeschaltet, schaltet sie ihn nach einem Update auf eine neuere Version
  einmal selbst wieder aus. Stürzt es erneut ab, geht er beim nächsten Start wieder an. Von Hand geschaltet bleibt er,
  wie er ist.

### Ab Agora 1.66: Input-Gain und Lift

- Die Karte „Audio“ zeigt den Signalweg von oben nach unten: **Input-Gain (vor Kompressor)** −24 … +24 dB,
  **Kompressor** (Threshold, Ratio), **Lift (nach Kompressor)** −12 … +24 dB. Der Lift ist der frühere
  Kompressor-„Gain“ (Make-up-Gain), es gibt also keine doppelte Verstärkung.
- Input-Gain und Lift wirken auch bei ausgeschaltetem Kompressor, auf Aufnahme und VU-Meter. Beides läuft im selben
  Audioeffekt wie der Kompressor. Er wird nur eingebunden, wenn etwas das Signal verändert (Kompressor an oder ein Gain ≠ 0 dB).
- Wird ein Gain erst während der Aufnahme verstellt und der Effekt war noch nicht eingebunden, wirkt er ab der nächsten
  Aufnahme (Hinweis in der Karte). „Gains auf 0 dB“ setzt beide zurück.

### Ab Brando 2.05: Projektname

- Feld **Projektname** oben rechts, über „Eingänge“. Der Name wird als Speichername verwendet:
  `Projektname_2026-12-01_09-41-05.mp4`. Datum und Uhrzeit bleiben drin, damit nie eine Aufnahme überschrieben wird
  (gibt es die Datei trotzdem schon, hängt die App `_2`, `_3` … an).
- Leer = bisheriges Verhalten: Name nach dem Muster aus den Einstellungen (Standard `Aufnahme_{date}_{time}`).
- Enthält das Muster `{project}`, gilt das Muster (z. B. `{date}_{project}_{device}`); sonst ersetzt der Projektname
  das Muster durch `{project}_{date}_{time}`.
- Gültige Zeichen: `< > : " / \ | ? *` und Steuerzeichen nimmt das Feld gar nicht an (auch nicht beim Einfügen), darunter
  steht, welche Zeichen abgewiesen wurden. Punkte und Leerzeichen am Ende fallen weg, reservierte Windows-Namen
  (CON, PRN, AUX, NUL, COM1–9, LPT1–9) bekommen ein `_` davor, höchstens 80 Zeichen. Darunter zeigt die Seite den
  Dateinamen der nächsten Aufnahme.
- Der Projektname wird gespeichert (`RecordingOptions.ProjectName`) und ist während der Aufnahme gesperrt.
- Regeln in `Core/Recording/FileNameRules.cs` (fest für Windows, nicht `Path.GetInvalidFileNameChars()`),
  Tests in `FileNameRulesTests`.

### Ab Brando 2.11: Immer quadratische Pixel

Manche Grabber melden Windows ein falsches Pixel-Seitenverhältnis (z. B. 16:9 statt 1:1). Media Foundation übernimmt das in
die Aufnahme, obwohl das Profil 1:1 verlangt; Premiere zeigt die Datei dann gestaucht (Eigenschaften: Pixel-Seitenverhältnis 1,7778).

- Nach jeder Aufnahme (auch nach einem Abbruch durch Geräteausfall) setzt `PixelAspectFixer` (Core/Recording) die Datei auf 1:1:
  `pasp`-Box, `sample_aspect_ratio` im H.264-/HEVC-SPS (in `avcC`/`hvcC` und vor jedem Keyframe im Datenstrom) und die
  Anzeigegröße im `tkhd`. Es werden nur Metadaten an Ort und Stelle überschrieben, das Bild wird nicht neu kodiert, die
  Dateigröße bleibt gleich. Dateien mit 1:1 bleiben unverändert; WMV wird nicht angefasst.
- Das Protokoll zeigt pro Aufnahme, was gefunden wurde (z. B. `pasp 16:9; SPS (avcC) 16:9 → auf 1:1 korrigiert`), und unter
  „Gerätedetails“ bzw. „Aufnahme vorbereiten“ das Pixel-Seitenverhältnis, das die Quelle meldet.
- Ältere Aufnahmen lassen sich ohne Neukodieren z. B. so reparieren:
  `ffmpeg -i alt.mp4 -c copy -bsf:v h264_metadata=sample_aspect_ratio=1/1 -aspect 16:9 neu.mp4`
  (bei HEVC `hevc_metadata` statt `h264_metadata`).
