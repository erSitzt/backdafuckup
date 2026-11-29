---
routes: [/backups]
manual: restore#find-a-restore-point
---
# Backups & Restore

Every backed-up VM, computer and Kubernetes namespace with its newest restore point. Expand one to see all its restore
points.

## Everyone
- **By job** and **By VM** switch the grouping; the search and the filters narrow the list (for example **Missed a run**
  or **No restore point**).

## Restore operator
- **Restore** on a row restores from the newest restore point; **Restore** in the expanded list from an older one.
- From a restore point you can restore the entire VM, files and folders, SQL Server databases or Active Directory
  objects, or start an instant recovery.

## Operator
- **Verify all data** in a restore point's menu (**⋮**) reads and checks every block of it.

## Administrator
- **Delete restore point** in the same menu removes a restore point for good.
