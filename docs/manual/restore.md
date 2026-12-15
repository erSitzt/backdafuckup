---
audience: [restore-operator, sql-publisher]
group: restore
order: 10
---
# Restore

You restore from a [restore point](glossary.md#restore-point): the state of a VM, computer or Kubernetes namespace at
the time of one backup. From one restore point you can bring back the whole machine, single files and folders, SQL
Server databases or Active Directory objects. This chapter shows how to find a restore point, what you can restore from
it, and how to verify or delete restore points.

You need the Restore operator role, for everything or on an object group that holds the VM or computer. SQL publishers
work on the **SQL Server** page only; see [Publishing SQL Server databases](sql-publishing.md).

## What your role allows

| Role | What you can restore |
|---|---|
| Restore operator | Everything: whole VMs, computers as VMs, files and folders (download, into a VM, onto a share), SQL Server databases, Active Directory objects, Kubernetes namespaces, from tape, instant recovery. |
| Restore operator on an object group | The VMs and computers of the group: a VM over itself or as a new VM into the pool or vCenter it was backed up from; files as a download or back into a VM or computer of the group through its agent; SQL Server databases from and onto the group's VMs; Active Directory objects when the backed-up and the live domain controller are both in your groups; instant recovery of the group's VMs. |
| SQL publisher (on an object group) | Publish copies of SQL Server databases onto the instances of the group, and export .bak files. |
| Operator | Also verify restore points. |
| Administrator | Also delete restore points. |

A Restore operator on an object group cannot restore a computer as a VM, Kubernetes namespaces, or anything from tape,
and cannot restore files onto a share or over SSH. An action your role does not allow is greyed out; hover over it to
see which role it needs. See [What your role can do](your-role.md).

## Find a restore point

1. Open **Restore → Backups & Restore**. With a role only on object groups, **Backups & Restore** is directly in the
   menu.
2. Choose **By job** or **By VM** at the top (**By VM or namespace** once there are Kubernetes namespaces). **By job**
   shows one block per backup job; **By VM** shows each VM once, with all its jobs.
3. Narrow the list with the search box and the filters: **Jobs**, **Repository**, **Contains**, **Consistency**,
   **State**, **Newest point** and **Sort**. On a phone, select **Filters** first.
4. Select a row to expand it. It shows all restore points of the VM in that job, newest first.

![Backups & Restore: one row per VM, grouped by job, with its newest restore point and what it contains](images/backups.png)

The row of a VM shows its newest restore point and how many it has. The chips tell you what a restore point holds:

| Chip | Meaning |
|---|---|
| **application-consistent** | The applications in the guest had written everything to disk ([application-consistent](glossary.md#application-consistent)). |
| **crash-consistent** | Like after a power failure ([crash-consistent](glossary.md#crash-consistent)). Orange with a warning when it was meant to be application-consistent. |
| **RAM** | A snapshot with memory: the VM can resume where it was. |
| **SQL-consistent** | SQL Server databases, every user database application-consistent. The system databases (master, model, msdb) do not count. |
| **SQL 2/3 consistent** | Orange: of three user databases, two are application-consistent and one is only crash-consistent. The restore point's SQL Server browser says why. |
| **SQL 3** | Three SQL Server databases whose consistency was not recorded (restore points of earlier versions), or only system databases. |
| **AD** | A domain controller: its Active Directory database is in the restore point. |
| **copy** | A copy made by a [copy job](copy-jobs.md). Restore from it like from any restore point. |
| **on tape** | A copy is also on [tape](tape.md). |

A row marked **missed a run** has no restore point since the job's last scheduled run. **no restore point** means the VM
is in the job but every run failed for it, or it was added recently. Restore points of deleted jobs are listed under
**Without job**.

To restore, select **Restore**:
- **Restore** on the row of a VM restores from its newest restore point.
- **Restore** on a restore point in the expanded list restores from that one.

Both open a menu of what you can restore from that restore point.

> [!TIP]
> Filters, grouping and sort are part of the page address. Bookmark a filtered view, for example every VM that missed a
> run, to open it again later.

## What you can restore

The menu shows only what the restore point holds.

![The Restore menu of a SQL Server VM: the entire VM, files and folders, or SQL Server databases](images/restore-menu.png)

| Menu item | What it does | Read more |
|---|---|---|
| **Entire VM** | Restores the VM to where it was or as a new VM. The wizard also leads to instant recovery. | [Restore an entire VM](restore-vm.md) |
| **As a VM (XCP-ng, vSphere or Hyper-V)** | Restores a physical computer as a new VM. | [Restore a computer as a VM](restore-vm.md#restore-a-computer-as-a-vm) |
| **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)** | Runs a computer as a VM straight from the backup, within minutes. | [Instant recovery](instant-recovery.md) |
| **Files and folders** | Opens the restore point in a file browser: download files, or restore them into the VM or onto a share. | [Files and folders](file-restore.md) |
| **SQL Server databases** | Restores, publishes or exports the databases of the restore point. | [SQL Server databases](sql-server.md) |
| **Active Directory objects** | Compares the backup of a domain controller with the live directory and restores objects and group policies. | [Active Directory](active-directory.md) |
| **Namespace, apps or PVCs**, **Files and folders of a PVC**, **Objects: compare and pick** | Restores a Kubernetes namespace or parts of it. | [Restore Kubernetes namespaces](kubernetes-restore.md) |
| **Whole cluster from this run** | Restores a whole Kubernetes cluster from one backup run: its cluster-wide objects, then its namespaces. | [Restore Kubernetes namespaces](kubernetes-restore.md) |

A restore point that exists only on tape is restored from **Storage Hardware → Tape**, tab **On tape**. See
[Restore a VM from tape](restore-vm.md#restore-a-vm-from-tape).

Every restore runs as a [session](glossary.md#session). When you start one, its page opens with the progress and the
log; you find it later under **History**.

## SQL Server databases

There are two ways to SQL Server databases:
- **Restore** → **SQL Server databases** on a restore point opens the databases of that restore point. You restore a
  database as a new one or over the original, publish it for a while, or export it.
- **Restore → SQL Server** lists every database in the catalog with its log chain. Open one to restore it to the time
  of one of its restore points, or to any second its log backups cover.

Both are described in [SQL Server databases](sql-server.md).

SQL publishers use the **SQL Server** page only. They publish copies of databases onto the instances of their object
groups and export .bak files, but restore nothing over a database. See
[Publishing SQL Server databases](sql-publishing.md).

## Verify a restore point

Verifying reads every block of a restore point from the repository and checks it. You need the Operator role, or
Operator on an object group that holds the VM or computer. Restore points of Kubernetes namespaces need the global role.

1. Open **Restore → Backups & Restore**.
2. Select the row of the VM to expand it.
3. Open the restore point's menu (**⋮**).
4. Select **Verify all data**.

A message says that the check started. When it is done, a second message says that all blocks are intact, or lists the
first problems it found. If it finds problems, restore from another restore point and ask an administrator to check the
repository.

## Delete a restore point

You need the Administrator role. A deleted restore point cannot be restored or brought back.

1. Open **Restore → Backups & Restore**.
2. Select the row of the VM to expand it.
3. Open the restore point's menu (**⋮**).
4. Select **Delete restore point**.
5. Confirm with **Delete**.

You rarely need this: each job deletes its older restore points itself after every run, by its retention (see
[Backup jobs](backup-jobs.md)). Deleting a job keeps its restore points under **Without job** until you delete them.
To delete all restore points of a job, of one object or without a job at once, see
[Delete backups from a repository](repositories.md#delete-backups-from-a-repository).

> [!NOTE]
> A restore point that an open file browser or a running instant recovery uses is kept until they end.
>
> A restore point in an S3 repository with [immutable restore points](s3-repositories.md#object-lock) shows
> **immutable until …**. Until then nobody can delete it, and **Delete restore point** is greyed out.
