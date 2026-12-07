---
routes: [/copy-jobs/new, /copy-jobs/{Id:guid}]
manual: copy-jobs#create-a-copy-job
---
# Copy Job

Copies the restore points of backup jobs into another repository, with a retention of its own.

## Everyone
- Without the Administrator role you can look at the settings, but not save them.

## Administrator
- **Into repository** must be another repository than the backup jobs' own, with the same block size.
- **Right after each run of a backup job (and its SQL Server backups)** or **On a schedule**; a time window and **At most
  MB/s (empty: no limit)** keep copies off a slow link during the day.
- **Restore points**, **Weekly**, **Monthly** and **Yearly** are the copies' own retention. Only what it keeps is copied.
- **Remove** deletes the copy job; its copies stay as restore points until they are deleted.
