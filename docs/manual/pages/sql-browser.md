---
routes: [/sql/{RestorePointId:guid}]
manual: sql-server#restore-from-a-restore-point
---
# Restore SQL Server Databases

The SQL Server instances and databases of one restore point. Restore a database, publish it for a while, or export it.

## Everyone
- Select a database on the left for its files, sizes and consistency; a database that cannot be restored lists why.
- Select an instance for its version, edition and folders.

## Restore operator
- **Restore** writes the database as a new database, or over the original database in its VM.
- **Publish** attaches the database from the backup to an instance for a while, without copying it; **Unpublish** on the
  session page removes it again.
- **Export files** downloads the database files with a script that attaches them; **Export .bak** makes a native SQL
  Server backup, which **Download .bak** on the session page gets.
- In each dialog, choose the **Target VM** and the **Account**, then select **Connect** to list the instances.
