---
routes: [/jobs]
manual: backup-jobs
---
# Backup Jobs

What is backed up, where to and when. SQL Server backups, copy jobs and tape jobs have their own lists further down.

## Everyone
- Select a job's name to see its last run; a job that has not run yet opens its settings. The pencil button (**Edit**;
  without the Administrator role the gear button, **Settings**) opens them at any time.
- **Last result** and **Last run** show how the latest run went. The eye button of a running job opens its session.
- With a role on object groups, you see the jobs that back up the VMs and computers of your groups.
- On a narrow screen (a phone), the fast-forward, pause and bin buttons are in the job's menu (**⋮**).

## Operator
- The play button runs a job now, as an incremental backup. The fast-forward button (**Run an active full**) reads every
  disk completely.
- The pause button (**Disable**) pauses a job's schedule and its SQL Server backups; the same button (**Enable**) starts
  them again.
- The play button of a copy job starts a copy now.

## Administrator
- **New job** creates a backup job; the pencil button (**Edit**) changes it.
- The bin button (**Delete**) removes the job. Its restore points stay.
- **New copy job** copies the restore points of backup jobs into another repository.
