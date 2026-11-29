---
routes: [/jobs/new, /jobs/{Id:guid}]
manual: backup-jobs#create-a-backup-job
---
# Backup Job

The steps of a backup job: its name and what it backs up, the VMs or computers, the repository and retention, the
schedule and a summary.

## Everyone
- The dots at the top move between the steps and show what was chosen in each. Nothing is saved before **Create job** or
  **Save job**.

## Administrator
- **Restore points to keep** decides how many restore points of each VM or computer stay; **Weekly**, **Monthly** and
  **Yearly** keep some for longer.
- **Transport and performance**, **Guest processing** and **SQL Server backups (log chain)** are the optional sections of
  the step **Storage and processing**.
- **Job enabled** in the summary: turned off, the job is saved but does not run on its schedule.
- A saved job keeps what it backs up (VMs, namespaces or computers); create a new job for another kind.
