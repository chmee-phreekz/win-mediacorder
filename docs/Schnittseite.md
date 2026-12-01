# Schnittseite (Seite 2) – erste Version

## Bedienung

| Aktion | Wie |
|---|---|
| Importieren | Button „Importieren“, Strg+I, oder Dateien aus dem Explorer auf die Seite ziehen (Video, Audio, Bilder) |
| Auf Timeline legen | Aus dem Medienpool auf V1/V2/A1 ziehen, Doppelklick (hängt an V1 an, Audio an A1), „Auf V1“ / „Auf V2“ / „Auf A1“ (V2 und A1 am Abspielkopf) |
| Audiospur A1 | Eigene Spur nur für Audiodateien (MP3, WAV, M4A, AAC, WMA, FLAC), z. B. Musik oder Sprecher. Audio landet immer auf A1, Videos und Bilder nie. Der Ton von A1 wird mit dem Ton der Videoclips gemischt |
| Verschieben | Clip ziehen, auch zwischen V1 und V2 (Audioclips bleiben auf A1); rastet an Clipkanten, 0 und Abspielkopf ein |
| Trimmen | Linke/rechte Clipkante ziehen (begrenzt durch Quelllänge und Nachbarclips) |
| Teilen (Schere) | C oder „Teilen“: ausgewählter Clip am Abspielkopf, ohne Auswahl alle Spuren |
| Entfernen | Entf (Lücke bleibt), Umschalt+Entf (Lücke schließt sich). Ist ein Marker angeklickt, löscht Entf den Marker |
| In-/Out-Punkt | I = In-Punkt, O = Out-Punkt am Abspielkopf |
| Teil ausschneiden | I / O setzen, dann X oder „Bereich ausschneiden“: schneidet auf allen Spuren (inkl. A1) und schließt die Lücke |
| Marker | M setzt ein farbiges Fähnchen am Abspielkopf (Farbe wechselt reihum). Fähnchen anklicken = auswählen und hinspringen, Entf = löschen, Rechtsklick = Farbe ändern oder löschen. Umschalt+← / → springt zum vorherigen/nächsten Marker. Clips rasten an Markern ein |
| Stumm | Umschalt+M schaltet den Ton des ausgewählten Clips stumm (Wellenform wird blass) |
| Medium entfernen | Papierkorb im Medienpool oder Rechtsklick. Clips auf der Timeline werden nach Rückfrage mit entfernt, der Rückgängig-Verlauf wird bereinigt |
| Wiedergabe | Leertaste startet/stoppt die Wiedergabe, und nur das: auch wenn gerade ein Knopf oder eine Liste den Fokus hat. ← / → ein Bild, Pos1 / Ende |
| Rückgängig | Strg+Z, Strg+Y bzw. Strg+Umschalt+Z (200 Schritte) |
| Zoom | Strg+Mausrad, Zoom-Regler, „Ganze Timeline zeigen“ |
| Export | Strg+E oder „Exportieren“ |
| Effekte | Symbol links neben der Timeline auf einen Clip ziehen (siehe unten). Rechtsklick auf den Clip: Dauer ändern, Effekt entfernen |

Alle Tastenkürzel ruhen, solange in ein Textfeld getippt wird oder ein Dialog (z. B. Export) offen ist.

Marker gehören nicht zum Rückgängig-Verlauf (Strg+Z stellt keine gelöschten Marker wieder her). Beim Ausschneiden eines Bereichs (X) entfallen Marker darin, spätere rücken mit nach vorn. Marker werden nicht exportiert und noch nicht mit einem Projekt gespeichert.

## Bild-Schnellzugriff (ab Brando 2.06)

Über der Medienliste liegen drei Bildkacheln mit Vorschaubild. Sie lassen sich wie Medien aus der Liste auf V1 oder V2
ziehen; Doppelklick hängt das Bild ans Ende von V1. Die Kacheln stehen im selben Raster wie die Knöpfe
„Auf V1/V2/A1“ und sind genauso hoch (32 px), also nie größer als diese.

- Quelle: Ordner unter **Einstellungen > Schnitt > Bild-Schnellzugriff** (`edit-settings.json`, `QuickImagesFolder`).
- Es zählen die ersten drei Bilder (PNG, JPG, BMP, GIF, TIFF) der obersten Ordnerebene, sortiert wie im Explorer
  (`Bild2` vor `Bild10`), ohne versteckte Dateien (`Core/Editing/QuickImages`).
- Gelesen wird beim Start, beim Ordnerwechsel und per **Aktualisieren** in den Einstellungen. Das Vorschaubild kommt
  direkt aus der Datei, damit geänderte Bilder nach dem Aktualisieren sichtbar sind.
- Kein Ordner oder keine Bilder: Bereich ausgeblendet. Weniger als drei Bilder: die übrigen Kacheln bleiben leer und gedimmt.
- Die Bilder landen nicht in der Medienliste. Sie werden erst beim Ziehen im Projekt registriert; Clips, die schon auf
  der Timeline liegen, behalten ihr Bild auch nach dem Aktualisieren.

## Effekte

Links neben der Timeline liegen sechs Symbole in zwei Spalten: links Video (blauer Rand), rechts Audio (grüner Rand). Ein Symbol wird per Drag-and-drop auf einen Clip gezogen. Bei Blenden zählt, wo man ablegt: vordere Clip-Hälfte = Anfang, hintere = Ende (die Zielhälfte wird beim Ziehen hell markiert). Effekte erscheinen im Clip als Kürzel und als Keile (Blenden), sie wirken in Vorschau und Export und sind rückgängig machbar.

| Symbol | Wirkung |
|---|---|
| Überblendung | Vorne abgelegt: Überblendung vom vorherigen Clip derselben Spur. Hinten abgelegt: Überblendung zum nächsten Clip. Standard 1 s. Ohne vorherigen Clip wird aus Schwarz (V1) bzw. über das Bild von V1 (V2) eingeblendet |
| Schwarzblende | Vorne: aus Schwarz einblenden. Hinten: nach Schwarz abblenden. Standard 1 s |
| Farblook (LUT) | Fragt nach einer .cube-Datei und legt sie auf den ganzen Clip, mit demselben LUT-Effekt wie auf der Aufnahmeseite |
| Ton optimieren | Auf -3 dBFS normalisieren, dann Kompressor -16 dB Schwelle, 3:1, +10 dB |
| Sprache | Low-Cut 100 Hz, High-Cut 8 kHz (je 12 dB/Oktave), auf -3 dBFS normalisieren |
| Ton blenden | Vorne: Ton einblenden. Hinten: ausblenden. Standard 1 s, weicher Verlauf |

Warum diese dritten Effekte: Der **Farblook** nutzt den vorhandenen LUT-Effekt der Aufnahme weiter, so bekommen auch nachträglich importierte Clips denselben Look. **Ton blenden** ist das Gegenstück zur Schwarzblende für den Ton, vor allem für Musik auf A1, die sonst hart einsetzt oder abbricht.

Regeln:
- Bildeffekte nur auf Clips mit Bild (V1/V2), Toneffekte nur auf Clips mit Ton (A1 oder Video mit Ton).
- Blenden werden auf die halbe Cliplänge begrenzt. Dauer per Rechtsklick: 0,5 / 1 / 2 / 3 / 5 s.
- Teilen: Einblendungen bleiben am linken Teil, Ausblendungen am rechten, LUT und Toneffekte an beiden. Schneidet man die Kante mit einer Blende weg, entfällt diese Blende.
- Überblendung braucht Material hinter dem Ende des vorherigen Clips (Nachlauf). Fehlt es, kommt der Rest der Blende aus Schwarz; die App weist darauf hin.
- Normalisieren nimmt den Spitzenpegel aus der Wellenform des genutzten Bereichs. Ein Limiter bei -0,5 dBFS fängt Spitzen ab, die die Wellenform (8 kHz, Mono) unterschätzt.

Technik: `Core/Editing/ClipEffect.cs` (Modell), `Core/Effects` (Zeitbezug, Blendenkurven, Planung), `Core/Audio/AudioChain.cs` + `Biquad.cs` (Tonkette), in `MediaRecorder.Effects` die neuen Media-Foundation-Effekte `ClipVideoEffect` (BGRA, Blenden) und `ClipAudioEffect` (Tonkette), beide in `Package.appxmanifest` registriert.

## Aufbau

- `Core/Editing/Timeline.cs`: Schnittmodell ohne UI, unveränderliche Clips, Undo/Redo über Schnappschüsse. Clips einer Spur überlappen sich nie.
- `Core/Editing/Geometry.cs`: `AspectFit` = größtes unverzerrtes Rechteck, zentriert. Wird für Vorschaurahmen und V2-Overlay benutzt.
- `App/Services/Editing/CompositionBuilder.cs`: Timeline → `Windows.Media.Editing.MediaComposition` (Media Foundation, dieselbe Basis wie die Aufnahme mit MediaCapture).
  - Grundbild: schwarzes PNG in exakt der Ausgabegröße über die ganze Länge (`Core/Editing/SolidPng.cs`). Damit ist der Koordinatenraum der Komposition immer die Ausgabegröße.
  - V1 und V2 → je eine `MediaOverlayLayer` (V2 darüber), jedes Overlay per AspectFit seitenrichtig und größtmöglich
  - Audiospur A1 → je Clip ein `BackgroundAudioTrack` mit Verzögerung und Trimmung
- `PreviewController`: erzeugt nach Änderungen (250 ms entprellt) einen neuen Vorschau-Stream, behält Position und Wiedergabe bei. Vorschau max. 1280 px Kantenlänge.
- Scrubben/Stillstand (ab Agora 1.56): Der Player wird im Stillstand nicht bewegt. Die Vorschau zeigt das bildgenaue Einzelbild der Komposition (`MediaComposition.GetThumbnailAsync`) über dem Player; es läuft immer nur ein Auftrag, Zwischenpositionen werden übersprungen. Während der Wiedergabe werden Sprünge über `SeekCompleted` zusammengefasst. Beim Start springt der Player einmal an die Abspielposition. Ein Fehler im Vorschau-Stream (z. B. Dekodierfehler) löst einmal einen automatischen Neuaufbau aus, erst ein zweiter wird gemeldet.
- `ExportService`: `RenderToFileAsync` mit Profil aus `EncodingProfileFactory`. Er schreibt erst in `name.exporting.mp4` und benennt die Datei erst nach Erfolg um. Ein Abbruch hinterlässt also keine kaputte Zieldatei.
- `Controls/TimelineControl.cs`: gezeichnete Timeline mit drei Spuren (V2 oben, V1, A1 unten), Wellenform der Tonspur im unteren Teil jedes Clips.
- `WaveformService` + `Core/Editing/Waveform.cs`: Hüllkurve (100 Werte/s) im Hintergrund nach dem Import.
- `Views/ExportDialog.cs`: Vorgaben, Container (MP4/WMV), Videocodec (H.264/HEVC/WMV9), Auflösung, Bildrate, Videobitrate, Audio (AAC/WMA, Bitrate, Abtastrate), Größenschätzung, Prüfung ungültiger Kombinationen.

## Projektformat

Oben rechts wählbar (1080p/720p/4K, 9:16, 1:1, 4:3, verschiedene Bildraten). Beim ersten Video auf einer leeren Timeline wird ein passendes Format automatisch gewählt. Vorschau und Export haben immer dieses Seitenverhältnis. Clips mit anderem Format werden unverzerrt mit schwarzen Rändern eingepasst.

## Annahmen, die auf Windows geprüft werden müssen

Hier gibt es kein Windows. Der C#-Code kompiliert ohne Warnungen (geprüft mit Platzhaltern für den XAML-Code), die XAML-Dateien und das Laufzeitverhalten sind aber ungetestet.

1. **Seitenverhältnis (behoben nach Test)**: V2 war verzerrt, weil die Overlay-Positionen im Raum des ersten V1-Clips ausgewertet wurden. Jetzt liegen beide Spuren als Overlays auf einem Grundbild in Ausgabegröße. Bitte erneut prüfen, auch mit V1-Clips in anderem Format und mit Lücken.
2. **Wellenform**: Der Ton wird per `MediaTranscoder` schneller als Echtzeit in ein 8-kHz-Mono-WAV im Temp-Ordner dekodiert. Bei Videodateien muss der Transcoder die Videospur dafür verwerfen, das ist auf Windows zu prüfen.
3. **Gedrehte Handyvideos** (Rotate90/270): die Größe wird getauscht, ob `MediaClip` die Drehung beim Rendern anwendet, ist ungeprüft.
4. **FLAC/PCM im MP4**: im Export bewusst nicht angeboten. Die Aufnahmeseite prüft das zur Laufzeit.
5. **HEVC** braucht die HEVC-Erweiterung aus dem Microsoft Store. Fehlt sie, meldet der Export „Codec nicht verfügbar“.

6. **Zeitbezug der Clip-Effekte**: Media Foundation dokumentiert nicht, ob der Zeitstempel eines Frames in einem Clip-Effekt der `MediaComposition` Quell-, Clip- oder Kompositionszeit ist. `ClipClock` erkennt das selbst, das Ergebnis steht nach jedem Export im Protokoll („Zeitbasis der Clip-Effekte“). Sitzen Blenden an der falschen Stelle, lässt sich die Deutung mit der Umgebungsvariable `MEDIARECORDER_EFFECT_TIMEBASE` (Source, Clip oder Composition) festlegen.
7. **Überblendung und Alpha**: Die Überblendung setzt voraus, dass die Overlay-Ebenen der `MediaComposition` die Deckkraft (Alpha) des Effekts übernehmen. Tun sie das nicht, wird daraus eine Blende aus Schwarz.
8. **Effekte an Overlays**: Effekte an `MediaOverlay`-Clips und an `BackgroundAudioTrack` sind dokumentierte API, im Zusammenspiel mit der Vorschau (`GeneratePreviewMediaStreamSource`) aber ungetestet.

## Bewusst noch nicht enthalten

Projekt speichern/laden, Lautstärkeregelung pro Clip (nur Stumm), Thumbnails in der Timeline, freie Position/Größe für V2 (Bild-im-Bild).

## Export-Dateiname (ab Brando 2.10)

Der Export schlägt im Recordings-Ordner `Projektname_rdy_Datum_Uhrzeit` vor, z. B. `Konzert Stadthalle_rdy_2026-12-01_11-56-00.mp4`
(„rdy“ = fertig geschnittene Version). Der Projektname kommt aus dem Feld auf der Aufnahmeseite und wird genauso bereinigt
wie dort. Ohne Projektname bleibt es bei `Schnitt_Datum_Uhrzeit`. Gibt es die Datei schon, hängt die App `_2`, `_3` … an.
Logik: `RecordingOptions.BuildExportFileName`, Tests in `ExportFileNameTests`.
