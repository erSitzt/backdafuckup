---
routes: [/administration/audit]
manual: users-and-roles#the-audit-log
translated-from: 877e45814c0b
---
# Audit Log

Wer was wann von wo getan hat und ob es funktioniert hat: Anmeldungen, Änderungen, Restores, Downloads und abgelehnte
Anfragen.

## Administrator {#administrator}
- **Time**, **User**, **Action**, **Result** und **Search** schränken die Liste ein. Eine Aktion lässt sich über ihren
  Anfang angeben, etwa `auth` oder `jobs.run`.
- Wählen Sie eine Zeile, um ihre Anfrage, die Adresse des Clients, das Ziel und die Session zu sehen.
- **Export CSV** lädt die Ereignisse des aktuellen Filters herunter.
- Ereignisse werden ein Jahr aufbewahrt. Niemand kann sie ändern oder löschen.
