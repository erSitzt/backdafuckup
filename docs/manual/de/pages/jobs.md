---
routes: [/jobs]
manual: backup-jobs
translated-from: 5b53f2d7cbcd
---
# Backup Jobs

Was gesichert wird, wohin und wann. SQL-Server-Backups, Copy-Jobs und Tape-Jobs haben weiter unten eigene Listen.

## Alle {#everyone}
- Wählen Sie den Namen eines Jobs, um seinen letzten Lauf zu sehen; ein Job, der noch nicht gelaufen ist, öffnet seine
  Einstellungen. Der Stift-Knopf (**Edit**; ohne die Rolle Administrator der Zahnrad-Knopf, **Settings**) öffnet sie
  jederzeit.
- **Last result** und **Last run** zeigen, wie der letzte Lauf ausging. Der Augen-Knopf eines laufenden Jobs öffnet
  seine Session.
- Mit einer Rolle auf Objektgruppen sehen Sie die Jobs, die die VMs und Computer Ihrer Gruppen sichern.
- Auf einem schmalen Bildschirm (Handy) stehen Vorspul-, Pause- und Papierkorb-Knopf im Menü des Jobs (**⋮**).

## Operator {#operator}
- Der Play-Knopf startet einen Job sofort, als inkrementelles Backup. Der Vorspul-Knopf (**Run an active full**) liest
  jeden Datenträger vollständig.
- Der Pause-Knopf (**Disable**) pausiert den Zeitplan eines Jobs und seine SQL-Server-Backups; derselbe Knopf
  (**Enable**) startet sie wieder.
- Der Play-Knopf eines Copy-Jobs startet sofort eine Kopie.

## Administrator {#administrator}
- **New job** legt einen Backup-Job an; der Stift-Knopf (**Edit**) ändert ihn.
- Der Papierkorb-Knopf (**Delete**) entfernt den Job. Seine Restore-Points bleiben.
- **New copy job** kopiert die Restore-Points von Backup-Jobs in ein anderes Repository.
