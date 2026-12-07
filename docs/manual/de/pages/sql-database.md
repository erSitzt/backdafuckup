---
routes: [/sql/databases/{Id:guid}]
manual: sql-server#restore-to-a-point-in-time
translated-from: 60e0c895f1c0
---
# SQL Server Database

Eine Datenbank: die Zeiten, die ihre Backups abdecken, und ein Restore, eine Bereitstellung oder ein Export zu einer
davon: zum Zeitpunkt eines Restore-Points oder zu jeder Sekunde, die ihre Log-Backups abdecken.

## Alle {#everyone}
- Auf der Zeitleiste ist Grün wiederherstellbar und Orange nicht abgedeckt; die rote Linie ist die gewählte Zeit.
- Ziehen Sie den Schieberegler, verwenden Sie die Knöpfe neben der gewählten Zeit, oder geben Sie die **Exact time** ein
  und wählen Sie **Use**. Die Zeile darunter sagt, welche Backups der Restore verwendet.

## SQL publisher {#sql-publisher}
- **Publish** hängt die Datenbank zur gewählten Zeit an eine Instanz Ihrer Gruppe an; es ist ausgegraut, wenn die Zeit
  von einem Vollbackup statt von einem Restore-Point ausgeht. Sein Tooltip nennt die Zeiten, die Sie bereitstellen
  können.
- **Export .bak** erstellt eine .bak-Datei des Restore-Points; **Download** unter **Full backups (.bak)** holt ein
  Vollbackup, das der Agent gemacht hat.

## Restore operator {#restore-operator}
- **Restore as a new database** lässt das Original, wie es ist.
- **Overwrite the original** setzt die Datenbank in ihrer VM auf die gewählte Zeit zurück; offene Verbindungen werden
  getrennt.
