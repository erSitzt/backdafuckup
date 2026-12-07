---
routes: [/ad/{RestorePointId:guid}]
manual: active-directory#open-the-directory-of-a-backup
translated-from: 98105d7763c8
---
# Active Directory Objects

Das Verzeichnis im Backup eines Domain Controllers, verglichen mit dem laufenden Verzeichnis. Stellen Sie einzelne
Objekte, Attribute oder Gruppenrichtlinien wieder her.

## Alle {#everyone}
- Zustände: changed, deleted, recycled und gone beziehen sich auf das laufende Verzeichnis jetzt; unveränderte Objekte
  sind wie im Backup.

## Restore operator {#restore-operator}
- Wählen Sie den **Domain controller** und ein **Windows account of the domain** (einen Domänenadministrator), dann
  **Open**.
- **State** → **Deleted or gone since the backup** ist die voreingestellte Liste; **Search further** sucht weiter im
  Backup.
- Haken Sie Objekte an und wählen Sie **Restore…**; die **Preview** zeigt jeden Schreibvorgang, bevor Sie mit dem Namen
  der Domäne bestätigen.
- Wählen Sie **Close**, wenn Sie fertig sind: Die geöffnete Kopie enthält jeden Passwort-Hash der Domäne.
