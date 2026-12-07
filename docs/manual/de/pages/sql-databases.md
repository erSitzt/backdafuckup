---
routes: [/sql/databases]
manual: sql-server#watch-the-log-chains
translated-from: 25b4ca2c9fbe
---
# SQL Server

Die Datenbanken der gesicherten SQL-Server-Instanzen: was ihre Backups abdecken und ob ihre Log-Kette intakt ist.
Öffnen Sie eine, um sie so wiederherzustellen oder bereitzustellen, wie sie bei einem ihrer Backups war, oder zu jeder
Sekunde, die ihre Log-Backups abdecken.

## Alle {#everyone}
- **Log chain** zeigt **intact**, **no full backup**, **broken**, **no log backups** oder **restore points only**;
  fahren Sie mit der Maus über den Chip, um den Grund zu sehen.
- **Restorable** ist der Zeitraum, in dem eine Datenbank wiederhergestellt werden kann. "Points in time" darunter heißt
  nur die Zeitpunkte ihrer Backups, ohne Log-Backups dazwischen. Wählen Sie eine Zeile, um die Datenbank zu öffnen.
- **Filter (VM, instance, database)** schränkt die Liste ein.

## SQL publisher {#sql-publisher}
- **My publishes** listet die Datenbanken, die Sie bereitgestellt haben und die jetzt angehängt sind; **Unpublish**
  entfernt eine.
- Öffnen Sie eine Datenbank und wählen Sie **Publish**, um eine Kopie davon an eine Instanz Ihrer Gruppe anzuhängen.

## Administrator {#administrator}
- Log-Backups werden je Backup-Job eingeschaltet, in **SQL Server backups (log chain)** des Schritts **Storage and
  processing**.
