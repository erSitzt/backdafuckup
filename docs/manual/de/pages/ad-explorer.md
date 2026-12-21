---
routes: [/ad/{RestorePointId:guid}]
manual: active-directory#open-the-directory-of-a-backup
translated-from: ae60c4943010
---
# Active Directory Objects

Das Verzeichnis im Backup eines Domain Controllers, verglichen mit dem laufenden Verzeichnis. Stellen Sie einzelne
Objekte, Attribute, Gruppenrichtlinien oder DNS-Zonen und -Einträge wieder her.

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
- **DNS**: Wählen Sie eine Zone, haken Sie geänderte Einstellungen und Namen an; Einträge nur im Backup sind angehakt,
  Einträge nur live werden nur entfernt, wenn sie angehakt sind. Eine gelöschte Zone wird als Ganzes wiederhergestellt.
- Wählen Sie **Close**, wenn Sie fertig sind: Die geöffnete Kopie enthält jeden Passwort-Hash der Domäne.
