---
routes: [/jobs/new, /jobs/{Id:guid}]
manual: backup-jobs#create-a-backup-job
---
# Backup job

The steps of a backup job: its name and kind, what it backs up, the repository and retention, the schedule and a
summary.

## Everyone
- The dots at the top move between the steps; nothing is saved before **Create job** or **Save job**.

## Administrator
- **Restore points to keep** decides how long backups are kept; **Weekly**, **Monthly** and **Yearly** keep some for
  longer.
- **Guest processing** makes backups application-consistent through the guest agent.
- A saved job keeps what it backs up (VMs, namespaces or computers); create a new job for another kind.
