---
routes: [/jobs/new, /jobs/{Id:guid}]
manual: backup-jobs#create-a-backup-job
translated-from: 2d78f005f2b4
---
# Backup Job

Die Schritte eines Backup-Jobs: sein Name und was er sichert, die VMs oder Computer, das Repository und die
Aufbewahrung, der Zeitplan und eine Zusammenfassung.

## Alle {#everyone}
- Die Punkte oben wechseln zwischen den Schritten und zeigen, was in jedem gewählt ist. Nichts wird gespeichert vor
  **Create job** oder **Save job**.

## Administrator {#administrator}
- **Restore points to keep** legt fest, wie viele Restore-Points jeder VM oder jedes Computers bleiben; **Weekly**,
  **Monthly** und **Yearly** behalten einige länger.
- **Selected (N)** im zweiten Schritt listet die gewählten VMs in der Reihenfolge, in der der Job sie startet; die
  Pfeile ändern sie, und **Settings** legt für eine VM fest, was vom Job abweicht und welche ihrer Datenträger das
  Backup auslässt.
- **Transport and performance**, **Guest processing** und **SQL Server backups (log chain)** sind die optionalen
  Abschnitte des Schritts **Storage and processing**.
- **Job enabled** in der Zusammenfassung: ausgeschaltet wird der Job gespeichert, läuft aber nicht nach seinem Zeitplan.
- Ein gespeicherter Job behält, was er sichert (VMs, Namespaces oder Computer); legen Sie für eine andere Art einen
  neuen Job an.
