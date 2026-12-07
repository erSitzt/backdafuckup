---
routes: [/jobs]
manual: backup-jobs
translated-from: 6d66292ecfcc
---
# Backup Jobs

Was gesichert wird, wohin und wann. SQL-Server-Backups, Copy-Jobs und Tape-Jobs haben weiter unten eigene Listen.

## Alle {#everyone}
- **Last result** und **Last run** zeigen, wie der letzte Lauf ausging. Der Augen-Knopf eines laufenden Jobs öffnet
  seine Session.
- Mit einer Rolle auf Objektgruppen sehen Sie die Jobs, die die VMs und Computer Ihrer Gruppen sichern.

## Operator {#operator}
- Der Play-Knopf startet einen Job sofort, als inkrementelles Backup. **Run an active full** im Menü des Jobs (**⋮**)
  liest jeden Datenträger vollständig.
- **Disable** im Menü des Jobs pausiert seinen Zeitplan und seine SQL-Server-Backups; **Enable** startet sie wieder.
- Der Play-Knopf eines Copy-Jobs startet sofort eine Kopie.

## Administrator {#administrator}
- **New job** legt einen Backup-Job an; wählen Sie den Namen eines Jobs, um ihn zu ändern.
- **Delete** im Menü des Jobs entfernt den Job. Seine Restore-Points bleiben.
- **New copy job** kopiert die Restore-Points von Backup-Jobs in ein anderes Repository.
