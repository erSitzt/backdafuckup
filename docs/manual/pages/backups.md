---
routes: [/backups]
manual: restore#find-a-restore-point
---
# Backups & Restore

Every backed-up VM, computer and Kubernetes namespace with its newest restore point. Expand a row to see all its restore
points and restore from any of them.

## Everyone
- **By job** and **By VM** (**By VM or namespace** when there are namespaces) switch the grouping. The search and the
  filters narrow the list, for example **State** → **Missed a run**, or **Contains** → **SQL Server**.
- The chips sum up a restore point: **application-consistent** or **crash-consistent**, **RAM**, **AD**, **copy**,
  **on tape**. Hover over a chip for what it means.
- Filters, grouping and sort are part of the address: bookmark a filtered view to open it again.

## Restore operator
- **Restore** on a row restores from the newest restore point; **Restore** in the expanded list from that one.
- The menu offers what the restore point holds: **Entire VM**, **Files and folders**, **SQL Server databases**,
  **Active Directory objects**, or for a namespace **Namespace, apps or PVCs**.
- A greyed-out entry needs another role, or the role on a group that holds the VM; hover over it to see which.

## Operator
- **Verify all data** in a restore point's menu (**⋮**) reads and checks every block of it.

## Administrator
- **Delete restore point** in the same menu removes a restore point for good. A restore point marked
  **immutable until …** (S3 Object Lock) can be deleted only after that.
