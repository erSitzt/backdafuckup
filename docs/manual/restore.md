---
audience: [restore-operator, sql-publisher]
group: restore
order: 10
---
# Restore

You restore from a [restore point](glossary.md#restore-point): a whole VM, files and folders, SQL Server databases or
Active Directory objects. You need the Restore operator role, globally or on an object group that holds the VM.

## Find a restore point

1. Open **Backups & Restore**.
2. Show the backups **By job** or **By VM**, and narrow the list with the search and the filters.
3. Expand a VM to see all its restore points.

**Restore** on a VM's row restores from its newest restore point. **Restore** on a restore point in the expanded list
restores from that one. Both open a menu of what can be restored from it.

## Restore an entire VM

Select **Restore** and then **Entire VM**. The wizard asks where the VM goes, onto which storage and into which networks,
and shows a summary before it starts.

## Files and folders

Select **Restore** and then **Files and folders**. Browse the VM's disks, select files and folders, then download them
or restore them into the VM or onto a share.

## SQL Server databases

Select **Restore** and then **SQL Server databases**. You can restore a database, publish a copy of it on an instance
for a while, or export it as a backup file. SQL publishers can publish and export on the instances of their object
groups.

## Active Directory objects

Select **Restore** and then **Active Directory objects** on a restore point of a domain controller. Compare the backup
with the directory as it is now and restore single objects or attributes.

## Verify a restore point

You need the Operator role. Open a restore point's menu (**⋮**) and select **Verify all data**. backdafuckup reads every
block of the restore point from the repository and checks it. When it is done, a message says that all blocks are
intact or lists the problems it found.
