# Seite „Recordings“

Fertige Schnitte auflisten und im Intranet (z. B. aufs Smartphone im WLAN) zum Download anbieten. Seit Agora 1.67.

## Ordner

- Fertige Schnitte liegen im Unterordner **`Recordings`** des Aufnahmeordners, oder in einem eigenen Ordner
  (Einstellungen > Speicherorte > Fertige Recordings, „Standard“ setzt zurück). Ohne eigenen Ordner zieht er mit dem Aufnahmeordner mit.
- Adresse, Port und Firewall des Download-Servers stehen seit Brando 2.01 im Einstellungs-Tab (Zahnrad). Auf der Seite selbst
  bleiben Ein/Aus, Link, QR-Code und ein Hinweis, wenn die Firewall nicht freigegeben ist.
- Der Exportdialog im Schnitt schlägt diesen Ordner vor (`Schnitt_JJJJ-MM-TT_HHMM.mp4`). Ein anderes Ziel ist weiter wählbar,
  erscheint dann aber nicht in der Liste.
- Die Liste aktualisiert sich selbst (Dateiüberwachung). Halbe Exporte (`*.exporting.mp4`) werden ausgeblendet.

## Liste

Spalten: Name, Datum, Zeit (Änderungszeit der Datei), Länge, Bitrate (gesamt, aus den Windows-Metadaten; fehlt sie,
der Durchschnitt aus Größe und Länge), Größe. Je Zeile: QR-Code, Abspielen (Standardplayer), im Explorer zeigen.
Doppelklick spielt ab.

## Download-Server

- Schalter **Download-Server (Intranet)**; der Zustand wird gespeichert, der Server startet beim nächsten App-Start wieder.
  Er läuft weiter, wenn man die Seite wechselt.
- **Adresse dieses PCs**: IPv4-Adresse für die Links. Vorschlag = echte Netzwerkkarte mit Gateway (meist die zum WLAN-Router);
  virtuelle Adapter (Hyper-V, WSL, VirtualBox, VPN) kommen ans Ende. Die Wahl wird gespeichert.
- **Port**: Standard 8090 (1024–65535).
- Adressen: `http://<IP>:<Port>/` Übersicht (für Handys optimiert), `/f/<Datei>` Download (als Anhang), `/v/<Datei>` Abspielen im Browser.
- QR-Code je Zeile = Download-Link der Datei, QR-Code neben dem Link oben = Übersichtsseite.
- Eigener kleiner HTTP-Server (`MediaRecorder.Core/Sharing/DownloadServer.cs`, TcpListener): kein `netsh http add urlacl`, keine
  zusätzliche Laufzeit. Nur GET/HEAD, nur Mediendateien direkt im Recordings-Ordner (kein Pfad, kein `..`), nur Absender aus
  privaten Netzen (10/8, 172.16/12, 192.168/16, link-lokal), Range-Anfragen (Fortsetzen, Vorspulen), max. 32 Verbindungen.
- Downloads und Fehler stehen im Protokoll (`Download-Server: …`).

## Firewall

Die App läuft als MSIX mit `runFullTrust`. Für solche Apps gilt die Windows-Firewall wie für normale Programme: die
Paket-Capability `privateNetworkClientServer` (im Manifest eingetragen) reicht allein nicht.

- **Install-MediaRecorder.ps1** (als Admin) legt die Regeln für Port 8090 an (`-DownloadPort` für einen anderen Port).
- In der App: **Firewall freigeben …** (eine UAC-Bestätigung). Nötig nach einem Portwechsel. Der Status daneben zeigt, ob die Regel existiert.
- Regeln (Gruppe „Media Recorder“): eine für den Port, eine für die App-Datei, beide eingehend, TCP, nur **lokales Subnetz**, alle Netzwerkprofile.
  Die Port-Regel übersteht App-Updates (der Paketpfad enthält die Version). Sperrregeln, die Windows anlegt, wenn man die
  Sicherheitsabfrage „Zugriff zulassen“ abbricht, entfernt „Firewall freigeben …“ für die aktuelle App wieder.

## Wenn das Handy nichts lädt

1. Server an? Link oben auf der Seite im Browser des PCs öffnen.
2. Handy im selben WLAN wie der PC (nicht im Gäste-WLAN, das trennt Geräte oft voneinander)?
3. Richtige Adresse gewählt (die des Netzes, in dem das Handy ist)?
4. Firewall-Status „freigegeben“? Sonst „Firewall freigeben …“.
5. Fremde Sicherheitssoftware mit eigener Firewall muss den Port extra freigeben.
