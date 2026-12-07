---
routes: [/sql/{RestorePointId:guid}]
manual: sql-server#restore-from-a-restore-point
translated-from: 634b81ae4e20
---
# Restore SQL Server Databases

Die SQL-Server-Instanzen und -Datenbanken eines Restore-Points. Stellen Sie eine Datenbank wieder her, stellen Sie sie
für eine Weile bereit oder exportieren Sie sie.

## Alle {#everyone}
- Wählen Sie links eine Datenbank, um ihre Dateien, Größen und Konsistenz zu sehen; eine Datenbank, die sich nicht
  wiederherstellen lässt, nennt den Grund.
- Wählen Sie eine Instanz, um ihre Version, Edition und Ordner zu sehen.

## Restore operator {#restore-operator}
- **Restore** schreibt die Datenbank als neue Datenbank oder über die ursprüngliche Datenbank in ihrer VM.
- **Publish** hängt die Datenbank aus dem Backup für eine Weile an eine Instanz an, ohne sie zu kopieren; **Unpublish**
  auf der Seite der Session entfernt sie wieder.
- **Export files** lädt die Datenbankdateien mit einem Skript herunter, das sie anhängt; **Export .bak** erstellt ein
  natives SQL-Server-Backup, das **Download .bak** auf der Seite der Session holt.
- Wählen Sie in jedem Dialog die **Target VM** und das **Account**, dann **Connect**, um die Instanzen aufzulisten.
