# VhdxRescue

Sucht Hyper-V-Dateien (vor allem `.vhdx`) auf einem versehentlich formatierten NTFS-Datenträger,
schätzt die Wiederherstellungsaussicht in Prozent und schreibt einen Kopierplan, mit dem ein späterer
Restore ohne erneuten Scan auskommt.

**Stand: Version 0.1.0, kompiliert (.NET 10), aber nicht an echten Daten getestet.** Vor dem Einsatz am
Server bitte zuerst gegen ein Test-Image laufen lassen (siehe unten).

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

`scan` (und `analyze`) schreiben automatisch `vhdxscan.restore.cmd` in den `--out`-Ordner: ein `restore`-Aufruf je
Kandidat, geordnet wie im Bericht. Darin nur `TARGET` anpassen (anderer Datenträger, genug Platz; der Kopf nennt die
Gesamtgröße) und nicht gewünschte Einträge mit `rem` abschalten. Die Dateien landen in den ursprünglichen
Ordnerstrukturen unter `TARGET`, Kandidaten ohne Namen unter `ohne-Namen`. Mehrfach gefundene Pfade erhalten `_id<Nr>`
im Namen. Kandidaten mit 0 % Aussicht sind abgeschaltet. Fehlgeschlagene Restores landen in `restore-fehler.txt`.

Statt `\\.\PhysicalDriveN` kann auch eine Image-Datei angegeben werden.

## Dateien im `--out`-Ordner

| Datei | Inhalt |
|---|---|
| `vhdxscan.log` | Lesbares Protokoll mit Fortschritt, Funden und dem Ergebnisbericht |
| `vhdxscan.hits.jsonl` | Rohfunde, während des Scans laufend geschrieben. Grundlage für `--resume` und `analyze` |
| `vhdxscan.result.json` | Ausgewertete Kandidaten mit Kopierplan (`Extents`). Grundlage für `restore` |
| `vhdxscan.restore.cmd` | Batch mit einem `restore`-Aufruf je Kandidat (wird bei `scan`/`analyze`/`script` neu geschrieben) |

Der Kopierplan besteht je Kandidat aus Abschnitten `FileOffset`, `DiskOffset`, `Length`.
`DiskOffset = -1` bedeutet: dieser Dateibereich bleibt mit Nullen gefüllt.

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

Pfade werden über die Elternverweise aufgelöst. Kandidaten unter `\VMS` oder `\VM` stehen im Bericht oben.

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
- Der Restore schreibt nur in eine neue Zieldatei und überschreibt nichts. Das Ziel muss auf einem
  anderen Datenträger liegen; das prüft das Tool nicht selbst.

## Vor dem Ernstfall testen

1. Eine kleine VHDX (z. B. 2 GB, dynamisch, NTFS, ein paar Dateien) auf einer Test-Partition anlegen.
2. Die Partition schnellformatieren.
3. `scan` und `restore` gegen diese Partition bzw. ein Image davon laufen lassen.
4. Die gerettete Datei mit `Mount-VHD -ReadOnly` einhängen und mit dem Original vergleichen.
