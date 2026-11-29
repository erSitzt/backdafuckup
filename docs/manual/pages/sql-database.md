---
routes: [/sql/databases/{Id:guid}]
manual: sql-server#restore-to-a-point-in-time
---
# SQL Server database

One database: the times its backups cover, and a restore, publish or export to any second of them.

## Everyone
- On the timeline, green is restorable and orange is not covered; the red line is the chosen time.
- Drag the slider, use the buttons beside the chosen time, or type the **Exact time (yyyy-MM-dd HH:mm:ss, local)** and
  select **Use**. The line below says which backups the restore uses.

## SQL publisher
- **Publish** attaches the database at the chosen time to an instance of your group; it is greyed out when the time
  starts from a full backup instead of a restore point.
- **Export .bak** makes a .bak file of the restore point; **Download** under **Full backups (.bak)** gets a full backup
  the agent took.

## Restore operator
- **Restore as a new database** keeps the original as it is.
- **Overwrite the original** puts the database in its VM back to the chosen time; open connections are dropped.
