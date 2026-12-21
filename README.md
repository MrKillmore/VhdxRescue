# VhdxRescue

Sucht Hyper-V-Dateien (vor allem `.vhdx`) auf einem versehentlich formatierten NTFS-Datenträger,
schätzt die Wiederherstellungsaussicht in Prozent und schreibt einen Kopierplan, mit dem ein späterer
Restore ohne erneuten Scan auskommt.

[![Lizenz: MIT](https://img.shields.io/badge/Lizenz-MIT-blue.svg)](LICENSE)
![Plattform: Windows x64](https://img.shields.io/badge/Plattform-Windows%20x64-lightgrey.svg)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4.svg)

**Version 1.0.0.** Getestet an Test-Datenträgern mit zerstörter MFT und an der Auswertung eines realen Falls. Vor dem
Einsatz an einem produktiven System bitte trotzdem zuerst gegen ein Test-Image laufen lassen (siehe
[Vor dem Ernstfall testen](#vor-dem-ernstfall-testen)).

> **Wichtig:** Das Tool liest den Quelldatenträger nur und schreibt ausschließlich in den `--out`-Ordner und in neue
> Zieldateien. Trotzdem gilt: Sobald ein Datenträger versehentlich formatiert wurde, **nichts mehr darauf schreiben**
> und am besten zuerst ein Image davon anlegen.

## Inhalt

- [Bauen](#bauen) · [Benutzung](#benutzung) · [Beispiel-Ablauf](#beispiel-ablauf)
- [Dateien im `--out`-Ordner](#dateien-im---out-ordner) · [Hyper-V-Dateitypen](#hyper-v-dateitypen)
- [Wie gesucht wird](#wie-gesucht-wird) · [Was die Prozentangabe bedeutet](#was-die-prozentangabe-bedeutet)
- [Grenzen](#grenzen) · [Projektaufbau](#projektaufbau) · [Haftungsausschluss](#haftungsausschluss) · [Lizenz](#lizenz)

## Bauen

Voraussetzung: .NET SDK 10 oder neuer auf einem beliebigen Windows-Rechner.

```
dotnet publish src\VhdxRescue -c Release
```

Ergebnis ist eine einzige, eigenständige Datei ohne .NET-Installation auf dem Zielsystem:

```
src\VhdxRescue\bin\Release\net10.0\win-x64\publish\VhdxRescue.exe
```

Die EXE ist rund 11 MB groß (self-contained, getrimmt, komprimiert). Das Trimmen verlangt, dass im Projekt keine
reflexionsbasierte Serialisierung genutzt wird; JSON läuft deshalb über Source Generatoren (`JsonContexts.cs`).

## Benutzung

Als Administrator starten. Der `--out`-Ordner darf **nicht** auf dem Quelldatenträger liegen.

Der Pfad des Datenträgers ist `\\.\PhysicalDrive` plus Datenträgernummer. Die Nummer steht in der
Datenträgerverwaltung oder in `Get-Disk`; den fertigen Pfad liefert:

```
Get-CimInstance Win32_DiskDrive | Select DeviceID, Model, @{n='GB';e={[int]($_.Size/1GB)}}
```

Nummer und Größe vor dem Scan sorgfältig prüfen.

```
VhdxRescue scan \\.\PhysicalDrive1 --out E:\rescue
VhdxRescue scan \\.\PhysicalDrive1 --out E:\rescue --resume     (nach Abbruch fortsetzen)
VhdxRescue analyze \\.\PhysicalDrive1 --out E:\rescue           (Auswertung wiederholen, ohne Scan)
VhdxRescue list --out E:\rescue                                 (Ergebnis erneut anzeigen)
VhdxRescue restore \\.\PhysicalDrive1 --id 3 --target F:\restore\srv01.vhdx --out E:\rescue
VhdxRescue script --out E:\rescue                               (Restore-Batch aus vorhandenem Ergebnis neu schreiben)
```

**Reihenfolge:** `scan` liest den Datenträger einmal (dauert lange) und wertet danach automatisch aus; einen weiteren
Aufruf braucht es normalerweise nicht. `analyze`, `list` und `script` wiederholen nur die Auswertung bzw. Ausgabe aus den
vorhandenen Dateien, `restore` kopiert einen Kandidaten. Danach die Batch-Datei anpassen und starten.

`scan` (und `analyze`) schreiben automatisch `vhdxscan.restore.cmd` in den `--out`-Ordner: ein `restore`-Aufruf je
Kandidat, geordnet wie im Bericht. Darin nur `TARGET` anpassen (anderer Datenträger, genug Platz; der Kopf nennt die
Gesamtgröße) und nicht gewünschte Einträge mit `rem` abschalten. Fehlgeschlagene Restores landen in `restore-fehler.txt`.

Beim Erzeugen wird automatisch aufgeräumt und geordnet:

- **Duplikate:** Gleicher Pfad, gleiche Größe und gleicher Kopierplan (derselbe Fund aus mehreren MFT-Kopien) werden zu
  einem Eintrag zusammengefasst; der mit der besten Aussicht bleibt. Gleiche Pfade mit anderem Inhalt bleiben beide
  erhalten und bekommen `_id<Nr>` im Namen.
- **VM-Gruppen:** `.vmcx`, `.vmgs` und `.vmrs` werden über die GUID im Dateinamen einer VM zugeordnet und landen in
  `<VM>\Virtual Machines`. Der Ordnername ist, wenn bekannt, der ursprüngliche VM-Ordner plus GUID-Anfang, sonst `VM_<GUID>`.
- **Platten zu VMs:** Wird beim Erzeugen die Quelle angegeben (`scan`/`analyze` tun das immer, `script <Quelle>` optional),
  liest das Tool die `.vmcx` und sucht darin nach `.vhdx`-/`.avhdx`-Namen. Passt ein Dateiname eindeutig zu genau einer VM,
  landet die Platte in `<VM>\Virtual Hard Disks`. Das ist eine Heuristik auf dem Rohinhalt, kein vollständiger Parser des
  vmcx-Formats (Texte liegen darin als UTF-16, Namen hängen teils ohne Trennzeichen aneinander; geprüft an echten
  Dateien von Windows 11/Server). Unklare oder mehrdeutige Fälle bleiben in ihrem ursprünglichen Pfad und werden
  kommentiert.
- **Inhaltsprüfung der `.vmcx`:** Beim Lesen prüft das Tool die Kennung `14 20 28 01` am Dateianfang. Der Kopf der
  Batch-Datei nennt, wie viele `.vmcx` an der Fundstelle gültig, ungültig oder nicht lesbar sind. "Ungültig" heißt: Die
  MFT kennt die Datei noch, aber an der Stelle liegen inzwischen andere Daten. Die Aussicht von 100 % bei einer `.vmcx`
  sagt nur, dass die Datenläufe lückenlos sind, nicht dass der Inhalt noch stimmt. Ungültige `.vmcx` werden deshalb
  in der Batch-Datei mit `rem` abgeschaltet (zählt im Kopf als "abgeschaltet", nicht in der Größenangabe); nicht lesbare
  bleiben aktiv, tragen aber einen Hinweis. Passt die angegebene Quelle in der Größe
  nicht zum Scan, wird das Lesen übersprungen und im Kopf gemeldet.
- **Cache-`.vmcx`:** Die kleinen Dateien aus `ProgramData\Microsoft\Windows\Hyper-V\Virtual Machines Cache` enthalten
  keine Platten, aber den VM-Namen und den ursprünglichen VM-Ordner. Das Tool nutzt sie für den Ordnernamen
  (`<Name>_<GUID-Anfang>`) und nennt den Ursprungsordner im Kopf der Batch-Datei. Dateien unter `\Resource Types\`
  sind Hyper-V-Host-Metadaten und werden nicht als VM gezählt.
- **VHDX ohne Namen** kommen nach `ohne-Namen`. Der Kommentar nennt benannte VHDX mit gleicher virtueller Größe und
  gleichem Gast-Aufbau als Indiz; zugeordnet wird nichts automatisch.
- Kandidaten mit 0 % Aussicht und `.vmcx` mit ungültigem Inhalt sind abgeschaltet (`rem`); zum Erzwingen das `rem` entfernen.

Statt `\\.\PhysicalDriveN` kann auch eine Image-Datei angegeben werden. Bei Datenträgern, deren Größe Windows nicht
meldet, gibt `--size <Bytes>` die Länge vor. `scan --no-analyze` liest nur und wertet erst später mit `analyze` aus.
Ein `restore` bricht ab, wenn die Quelle nicht die Größe des Scans hat oder die Zieldatei schon existiert.

## Beispiel-Ablauf

Beispiel mit erfundenen Namen: Auf Datenträger 1 lagen die virtuellen Maschinen `SRV01` und `SRV02`; er wurde
versehentlich schnellformatiert.

```
VhdxRescue scan \\.\PhysicalDrive1 --out E:\rescue
```

Der Bericht (`vhdxscan.log`) nennt je Kandidat Aussicht, Methode, Pfad und Größe (hier vereinfacht dargestellt):

```
#1  100 %  MFT  \Hyper-V\SRV01\Virtual Hard Disks\SRV01.vhdx   80 GB
#2   97 %  MFT  \Hyper-V\SRV02\Virtual Hard Disks\SRV02.vhdx  120 GB
#3   ?     Signatur  (ohne Namen)                                 40 GB
```

Danach in `E:\rescue\vhdxscan.restore.cmd` den Zielordner `TARGET` auf einen anderen Datenträger mit genug Platz setzen,
nicht gewünschte Zeilen mit `rem` abschalten und die Batch-Datei starten. Die gerettete `SRV01.vhdx` anschließend mit
`Mount-VHD -ReadOnly` einhängen und prüfen.

## Dateien im `--out`-Ordner

| Datei | Inhalt |
|---|---|
| `vhdxscan.log` | Lesbares Protokoll mit Fortschritt, Funden und dem Ergebnisbericht |
| `vhdxscan.hits.jsonl` | Rohfunde, während des Scans laufend geschrieben. Grundlage für `--resume` und `analyze` |
| `vhdxscan.result.json` | Ausgewertete Kandidaten mit Kopierplan (`Extents`). Grundlage für `restore` |
| `vhdxscan.restore.cmd` | Batch mit einem `restore`-Aufruf je Kandidat (wird bei `scan`/`analyze`/`script` neu geschrieben) |

Der Kopierplan besteht je Kandidat aus Abschnitten `FileOffset`, `DiskOffset`, `Length`.
`DiskOffset = -1` bedeutet: dieser Dateibereich bleibt mit Nullen gefüllt.

## Hyper-V-Dateitypen

| Endung | Inhalt | Vom Tool gesucht |
|---|---|---|
| `.vmcx` | VM-Konfiguration (binär) | ja |
| `.vmrs` | Laufzeitzustand der VM (Speicherinhalt bei Saved State und Checkpoints, binär) | ja |
| `.vmgs` | Gast-Zustand der VM (VM Guest State) | ja |
| `.vhdx` | Virtuelle Festplatte | ja, auch per Signatur ohne MFT |
| `.avhdx` | Differenzierende Platte eines Checkpoints | ja |
| `.vhds` | VHD Set: gemeinsam genutzte virtuelle Platte für Gast-Cluster (Metadaten) | ja |
| `.vhd` | Virtuelle Platte im alten Format | ja, ohne strukturelle Prüfung |
| `.xml`, `.vsv`, `.bin`, `.avhd` | Konfiguration und Saved State älterer Hyper-V-Versionen (2012 R2 und früher) bzw. alte Differenzplatte | nein |

Die `.vmcx`, `.vmgs` und `.vmrs` einer VM tragen dieselbe GUID im Dateinamen; darüber gruppiert das Restore-Skript sie.
Checkpoints legen zusätzlich eigene `.vmcx`/`.vmrs` im Ordner `Snapshots` ab. Quelle: Microsoft Learn,
[Hyper-V Features and Terminology Overview](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/features-terminology)
und [Antivirus-Ausschlüsse für Hyper-V-Hosts](https://learn.microsoft.com/en-us/troubleshoot/windows-server/virtualization/antivirus-exclusions-for-hyper-v-hosts).

## Wie gesucht wird

Der Scan liest den Datenträger einmal sequenziell und prüft jede 512-Byte-Grenze auf:

- `FILE`-Records der alten MFT, behalten werden Einträge mit den Endungen
  `.vhdx .avhdx .vhd .vhds .vmcx .vmrs .vmgs` sowie Erweiterungs-Records mit Datenläufen
- Verzeichniseinträge (`$INDEX_ROOT`, `INDX`) mit denselben Endungen: sie zeigen, welche Dateien es gab
- NTFS-Bootsektoren (zur Bestimmung von Volume-Start und Clustergröße)
- die VHDX-Dateikennung `vhdxfile`

Daraus entstehen Kandidaten auf zwei Wegen:

| Methode | Grundlage | Fragmentierte Dateien |
|---|---|---|
| `MFT`, `MFT+Signatur` | Alter MFT-Eintrag mit Datenläufen | Ja, exakte Lage aller Fragmente |
| `Fragmentkette` | Nur Erweiterungs-Records, Basis-Eintrag überschrieben | Teilweise |
| `Signatur` | `vhdxfile`-Kennung, Header, Regionstabelle, Metadaten, BAT | Nein, Annahme: zusammenhängend |

Pfade werden über die Elternverweise aufgelöst. Ist der Elternordner überschrieben, steht `<verloren #Nr>` im Pfad.

## Was die Prozentangabe bedeutet

Für jede auswertbare VHDX liest das Tool über die BAT Strukturen des Gastsystems, deren Inhalt
vorhersagbar ist: GPT-Header und Backup-GPT, NTFS-Bootsektoren, `$MFT`, `$MFTMirr`, bis zu 3000
Stichproben über die Gast-MFT (jeder Eintrag muss `FILE` und seine eigene Nummer tragen) sowie
`INDX`-Blöcke von Verzeichnissen.

**Aussicht = Anteil der geprüften Datenblöcke, die an der erwarteten Stelle liegen.**

- Bei `MFT`-Kandidaten zusätzlich begrenzt durch den Anteil der Cluster, den die Datenläufe abdecken.
- `?` heißt: nichts prüfbar, etwa bei Linux-Gästen ohne NTFS oder BitLocker im Gast.
- Geprüft werden nur Blöcke mit Dateisystem-Metadaten. Blöcke mit reinen Nutzdaten sind nicht prüfbar,
  die Zahl ist daher eine Hochrechnung und keine Garantie.
- Bei `Signatur`-Kandidaten nennt der Bericht die erste Abweichung als Dateioffset: bis dorthin liegt die
  Datei vermutlich zusammenhängend.

## Grenzen

- Fragmentierte VHDX ohne MFT-Eintrag werden erkannt und bewertet, aber nicht zusammengesetzt.
- Liegen schon die ersten Megabyte einer VHDX fragmentiert, wird die Signatur verworfen (steht im Log).
- Residente Dateien (sehr kleine Konfigurationsdateien) werden gefunden, aber nicht wiederhergestellt.
- `.vhd` (altes Format) wird gelistet, aber nicht strukturell geprüft.
- `.vmgs` und `.vmrs` werden nicht inhaltlich geprüft; ihre Aussicht sagt nur, dass die Datenläufe lückenlos sind.
- Nur NTFS-Quellen, nur Windows (x64). Ältere Hyper-V-Formate (`.xml`, `.vsv`, `.bin`, `.avhd`) werden nicht gesucht.
- Der Restore schreibt nur in eine neue Zieldatei und überschreibt nichts. Das Ziel muss auf einem
  anderen Datenträger liegen; das prüft das Tool nicht selbst.

## Vor dem Ernstfall testen

1. Eine kleine VHDX (z. B. 2 GB, dynamisch, NTFS, ein paar Dateien) auf einer Test-Partition anlegen.
2. Die Partition schnellformatieren.
3. `scan` und `restore` gegen diese Partition bzw. ein Image davon laufen lassen.
4. Die gerettete Datei mit `Mount-VHD -ReadOnly` einhängen und mit dem Original vergleichen.

## Projektaufbau

| Datei | Aufgabe |
|---|---|
| `Program.cs` | Kommandozeile und Ablauf der Befehle `scan`, `analyze`, `list`, `restore`, `script` |
| `Scanner.cs` | Sequenzielles Lesen des Datenträgers, Suche nach MFT-Records, Verzeichniseinträgen und Signaturen |
| `Ntfs.cs` | Auswertung von NTFS-Strukturen (`FILE`-Records, Datenläufe, `INDX`) |
| `Vhdx.cs` | Lesen von VHDX-Kopf, Regionstabelle, Metadaten und BAT |
| `GuestProbe.cs` | Plausibilitätsprüfung der Gast-Strukturen (GPT, NTFS) für die Prozentangabe |
| `Analyzer.cs` | Zusammenführen der Funde zu Kandidaten mit Kopierplan |
| `RestoreScript.cs` | Erzeugen der Restore-Batch (Duplikate, VM-Gruppen, `.vmcx`-Prüfung) |
| `DiskReader.cs`, `Journal.cs`, `Model.cs`, `JsonContexts.cs` | Datenträgerzugriff, Protokoll, Datenmodell, JSON-Source-Generator |

## Haftungsausschluss

Datenrettung ist kein exakter Vorgang. Das Tool liefert eine Schätzung, keine Garantie; die Software wird ohne jede
Gewährleistung bereitgestellt (siehe [Lizenz](LICENSE)). Der Einsatz erfolgt auf eigene Verantwortung, vor allem bei der
Wahl des Quelldatenträgers (`\\.\PhysicalDriveN`) und des Zielordners.

## Lizenz

[MIT-Lizenz](LICENSE), Copyright © 2026 H.-W. Schmidt
