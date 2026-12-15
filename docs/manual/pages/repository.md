---
routes: [/infrastructure/repositories/{Id:guid}]
manual: repositories#open-a-repository
---
# Repository

What one repository holds, per job and object; for a scale-out repository also its extents and chains.

## Everyone
- The tiles show the free space, the restore points, what they stored and the data reduction; below them follow the
  repository's settings and its last maintenance.
- **Contents** lists the backups per backup job, copy job and **Without job**, with the restore points and share of
  each VM, computer or namespace; **Show in Backups** in a row's menu (**⋮**) opens them on the Backups page.
- On a scale-out repository, **Extents** shows each extent's state, free space and chains; **Chains** shows on which
  extent each chain's new data goes, and why.

## Operator
- **Import missing restore points** adds the restore points the repository holds but the console does not know.

## Administrator
- **Delete from disk…** in a row's menu (**⋮**) deletes all restore points of a job or of one object, or all backups
  without a job (their SQL Server backups too), after a preview of what goes and what stays.
- **Remove unreferenced data now** frees the space of deleted restore points at once.
- On a scale-out repository, **Add extent** adds a directory on another volume and **Rebalance…** shows a plan first.
  An extent's menu (**⋮**) seals it, puts it into maintenance or evacuates it; a chain's menu moves it to another
  extent. **Settings** sets the space kept free for new chains and the window of the automatic rebalance.
