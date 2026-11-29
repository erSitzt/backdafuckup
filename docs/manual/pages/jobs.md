---
routes: [/jobs]
manual: backup-jobs
---
# Backup Jobs

What is backed up, where to and when. SQL Server backups, copy jobs and tape jobs have their own lists further down.

## Everyone
- **Last result** and **Last run** show how the latest run went. The eye button of a running job opens its session.
- With a role on object groups, you see the jobs that back up the VMs and computers of your groups.

## Operator
- The play button runs a job now, as an incremental backup. **Run an active full** in the job's menu (**⋮**) reads every
  disk completely.
- **Disable** in the job's menu pauses its schedule and its SQL Server backups; **Enable** starts them again.
- The play button of a copy job starts a copy now.

## Administrator
- **New job** creates a backup job; select a job's name to change it.
- **Delete** in the job's menu removes the job. Its restore points stay.
- **New copy job** copies the restore points of backup jobs into another repository.
