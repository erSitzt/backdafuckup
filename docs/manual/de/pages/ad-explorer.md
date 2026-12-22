---
routes: [/ad/{RestorePointId:guid}]
manual: active-directory#open-the-directory-of-a-backup
translated-from: 864055fa3753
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
- **Group policies**: Jede Richtlinie zeigt ihre Verknüpfungen (Domäne, OUs, Standorte) und ihren WMI-Filter; ein
  Restore fügt fehlende Verknüpfungen hinzu und holt den Filter zurück. **WMI filters** lassen sich für sich anhaken.
- Öffnen Sie ein Objekt: **Permissions** vergleicht Besitzer, Vererbung, Berechtigungs- und Überwachungseinträge;
  Einträge nur im Backup sind angehakt. **State** → **Permissions changed since the backup** findet Objekte, deren
  Berechtigungen sich unterscheiden.
- **Sites**: Standorte, Subnetze, Standortverknüpfungen, Brücken und Transporte der Gesamtstruktur; haken Sie an, was
  sich unterscheidet, und stellen Sie es wieder her. Dort zu schreiben braucht Enterprise Admins.
- **DNS**: Wählen Sie eine Zone, haken Sie geänderte Einstellungen und Namen an; Einträge nur im Backup sind angehakt,
  Einträge nur live werden nur entfernt, wenn sie angehakt sind. Eine gelöschte Zone wird als Ganzes wiederhergestellt.
- Wählen Sie **Close**, wenn Sie fertig sind: Die geöffnete Kopie enthält jeden Passwort-Hash der Domäne.

## Administrator {#administrator}
- **Restore authoritatively…** holt die angehakten Objekte mit ihren Passwörtern zurück, eine Organisationseinheit mit
  allem darunter. Active Directory steht auf diesem Domain Controller kurz still; der Dialog zeigt vorher jede Bedingung
  und jedes Risiko.
