---
routes: [/jobs]
manual: backup-jobs
---
# Backup Jobs

What is backed up, where to and when. Copy jobs, SQL Server backups and tape jobs have their own lists further down.

## Everyone
- **Last result** and **Last run** show how the latest run went; open **History** for its log.

## Operator
- The play button runs a job now, as an incremental backup. **Run an active full** in the job's menu (**⋮**) reads every
  disk completely.
- **Disable** in the job's menu pauses its schedule; **Enable** starts it again.

## Administrator
- **New job** creates a backup job; select a job's name to change it.
- **New copy job** copies the restore points of backup jobs into another repository.
