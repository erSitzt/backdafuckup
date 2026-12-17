---
routes: [/jobs]
manual: backup-jobs
translated-from: d9ec0715be7e
---
# Backup Jobs

Was gesichert wird, wohin und wann. SQL-Server-Backups, Copy-Jobs und Tape-Jobs haben weiter unten eigene Listen.

## Alle {#everyone}
- Wählen Sie den Namen eines Jobs, um seinen letzten Lauf zu sehen; ein Job, der noch nicht gelaufen ist, öffnet seine
  Einstellungen. **Edit** (oder **Settings**) im Menü des Jobs (**⋮**) öffnet sie jederzeit.
- **Last result** und **Last run** zeigen, wie der letzte Lauf ausging. Der Augen-Knopf eines laufenden Jobs öffnet
  seine Session.
- Mit einer Rolle auf Objektgruppen sehen Sie die Jobs, die die VMs und Computer Ihrer Gruppen sichern.

## Operator {#operator}
- Der Play-Knopf startet einen Job sofort, als inkrementelles Backup. **Run an active full** im Menü des Jobs (**⋮**)
  liest jeden Datenträger vollständig.
- **Disable** im Menü des Jobs pausiert seinen Zeitplan und seine SQL-Server-Backups; **Enable** startet sie wieder.
- Der Play-Knopf eines Copy-Jobs startet sofort eine Kopie.

## Administrator {#administrator}
- **New job** legt einen Backup-Job an; **Edit** im Menü eines Jobs (**⋮**) ändert ihn.
- **Delete** im Menü des Jobs entfernt den Job. Seine Restore-Points bleiben.
- **New copy job** kopiert die Restore-Points von Backup-Jobs in ein anderes Repository.
