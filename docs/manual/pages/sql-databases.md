---
routes: [/sql/databases]
manual: sql-server#watch-the-log-chains
---
# SQL Server

The databases of the backed-up SQL Server instances: what their backups cover and whether their log chain is intact.
Open one to restore or publish it as it was at one of its backups, or at any second its log backups cover.

## Everyone
- **Log chain** shows **intact**, **no full backup**, **broken**, **no log backups** or **restore points only**; hover
  over the chip for the reason.
- **Restorable** is the time a database can be restored in. "Points in time" below it means only the times of its
  backups, without log backups between them. Select a row to open the database.
- **Filter (VM, instance, database)** narrows the list.

## SQL publisher
- **My publishes** lists the databases you published that are attached now; **Unpublish** removes one.
- Open a database and select **Publish** to attach a copy of it to an instance of your group.

## Administrator
- Log backups are turned on per backup job, in **SQL Server backups (log chain)** of the step **Storage and
  processing**.
