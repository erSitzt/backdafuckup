---
audience: [administrator]
group: administration
order: 18
translated-from: 1e2f77b6f7a3
---
# Wie Backups gespeichert werden

Diese Seite erklärt, was ein Repository enthält und wie backdafuckup Backups darin ablegt: mit wie viel Platz Sie
rechnen können, was Sie nicht anfassen sollten und was ohne den Backup-Server noch geht. Jede Datei ist Byte für Byte in
[dem Repository-Format](https://github.com/erSitzt/backdafuckup/blob/main/docs/repository-format.md) beschrieben
(englisch).

## Blöcke, nur einmal gespeichert {#blocks-stored-once}

backdafuckup schneidet jeden Datenträger in Blöcke der Blockgröße des Repositorys: 1 MiB, wenn Sie keine andere gewählt
haben (siehe [Blockgröße, Kompression und Pack-Größe](repositories.md#block-size-compression-and-pack-size)). Jeder
Block heißt nach einem Fingerabdruck seines Inhalts (SHA-256).

- Ein Block, den das Repository schon hat, wird nicht noch einmal gespeichert, egal aus welcher VM, welchem Job oder
  welchem Restore-Point er kommt. Dasselbe Betriebssystem in zwanzig VMs braucht etwa den Platz von einem.
- Ein Block aus Nullen wird gar nicht gespeichert.
- Ein Block wird komprimiert, wenn er dadurch kleiner wird, und mit anderen Blöcken in Pack-Dateien der Pack-Größe des
  Repositorys abgelegt (64 MiB, wenn Sie nicht 256 MiB gewählt haben).

Dateien, die einzeln gesichert werden (Ordner eines Computers, Volumes in Kubernetes), und SQL-Server-Backupdateien
werden genauso in Blöcke geschnitten.

## Jeder Restore-Point ist vollständig {#every-restore-point-is-complete}

Ein Restore-Point listet jeden Block jedes Datenträgers, nicht nur die geänderten. Ein inkrementelles Backup liest und
speichert nur, was sich seit dem letzten Restore-Point des Jobs geändert hat, und übernimmt den Rest der Liste von
diesem. Deshalb:

- lässt sich jeder Restore-Point für sich wiederherstellen;
- macht das Löschen eines Restore-Points, des ältesten oder eines in der Mitte, nie einen anderen kaputt: Es gibt keine
  Ketten, die zusammengeführt, und keine Vollbackups, die neu gebaut werden müssen;
- liest ein Active Full jeden Datenträger noch einmal, speichert aber nur die Blöcke, die das Repository noch nicht hat.

## Was der Ordner eines Repositorys enthält {#what-the-folder-holds}

| Ordner oder Datei | Was darin liegt |
|---|---|
| `repo.json` | Was das Repository ist: sein Format, seine Blockgröße, Kompression und Verschlüsselung |
| `packs/` | Die Blöcke, in Pack-Dateien |
| `index/` | Welcher Block in welcher Pack-Datei liegt |
| `restore-points/` | Ein Ordner pro VM, Computer oder Namespace und darin ein Ordner pro Restore-Point: sein Manifest (`manifest.json`), die Liste der Blöcke jedes Datenträgers, die Konfiguration der VM |
| `sql-backups/` | Die SQL-Server-Backups, auf dieselbe Weise |
| `incoming/`, `tmp/` | Dateien, die gerade geschrieben werden |
| `chunks/` | Nur in älteren Repositories: eine Datei pro Block (siehe [Ein älteres Repository auf Pack-Dateien umstellen](repositories.md#convert-an-older-repository-to-pack-files)) |

Ein S3-Repository enthält dieselben Objekte in seinem Bucket, dazu `owner.json`, das den Server oder Proxy nennt, der
das Repository hält. In einem verschlüsselten Repository sind auch die Namen der Ordner und Dateien verschlüsselt: Sie
verraten weder Maschinen noch Zeiten (siehe [Verschlüsselung](repositories.md#encryption)).

## Wann ein Backup zählt {#when-a-backup-counts}

Ein Restore-Point existiert, sobald sein Manifest geschrieben ist, und das ist der letzte Schritt eines Backups. Hält
der Backup-Server oder ein Proxy während eines Backups an, ist der unfertige Restore-Point nicht im Repository. Die
Blöcke, die er schon geschrieben hat, bleiben: Das nächste Backup nutzt sie, oder die nächste Bereinigung entfernt sie.

## Wann der Platz zurückkommt {#when-space-comes-back}

Wird ein Restore-Point gelöscht, durch die Aufbewahrung eines Jobs oder von Hand, ist er sofort aus dem Repository
verschwunden. Seine Blöcke bleiben, solange ein anderer Restore-Point sie nutzt. Eine **Maintenance**-Session entfernt
danach die Blöcke, die nichts mehr nutzt:

- Eine Pack-Datei, die nichts mehr nutzt, wird gelöscht.
- Eine Pack-Datei, die zu einem Fünftel oder mehr ungenutzt ist (in einem S3-Repository zur Hälfte oder mehr), wird
  neu geschrieben, nur mit den Blöcken, die noch genutzt werden.
- Der Rest einer Pack-Datei wartet, bis ein späterer Lauf genug davon ungenutzt findet.

backdafuckup startet diese Bereinigung nach der Aufbewahrung und nachdem Sie Restore-Points gelöscht haben. Daten, die
in den letzten 10 Minuten geschrieben wurden, und Daten unter [Object Lock](s3-repositories.md#object-lock) werden nie
entfernt. Wenn Sie den Platz sofort brauchen, siehe
[Nicht mehr genutzte Daten jetzt entfernen](repositories.md#remove-unreferenced-data-now).

## Lassen Sie die Dateien in Ruhe {#leave-the-files-alone}

- Löschen, verschieben oder ändern Sie keine Dateien in einem Repository. Eine fehlende Pack-Datei macht jeden
  Restore-Point kaputt, der einen ihrer Blöcke nutzt, und das können alle sein.
- Halten Sie Virenscanner vom Ordner des Repositorys fern: Ein Scanner, der eine Datei sperrt oder in Quarantäne
  verschiebt, lässt Backups und Restores scheitern.
- Um ein Repository umzuziehen, entfernen Sie es aus der Konsole, kopieren den ganzen Ordner und fügen den neuen Pfad
  hinzu: backdafuckup importiert es mit seinen Restore-Points (siehe
  [Ein Repository aus der Konsole entfernen](repositories.md#remove-a-repository-from-the-console)).

## Ohne den Backup-Server {#without-the-backup-server}

- Ein anderer backdafuckup-Server fügt das Repository mit seinen Restore-Points hinzu, ein verschlüsseltes nur mit
  seinem Schlüssel (siehe [Einen vorhandenen Schlüssel hinzufügen](keys.md#add-an-existing-key)). Ist die Datenbank
  des Servers verloren, baut das den Katalog wieder auf.
- Das Format ist offen. Ein unverschlüsseltes Repository lässt sich mit einem kurzen Skript ohne backdafuckup lesen;
  [das Repository-Format](https://github.com/erSitzt/backdafuckup/blob/main/docs/repository-format.md#reading-a-repository-without-backdafuckup)
  zeigt eines, das einen Datenträger wiederherstellt (englisch).
