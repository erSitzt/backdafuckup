---
audience: [everyone]
group: start
order: 10
---
# How backdafuckup works

This chapter explains the parts of backdafuckup and how they fit together. Read it once; the other chapters build on it.

## Sources

A source is what you back up:
- the VMs of an **XCP-ng or XenServer pool** ([XCP-ng and XenServer pools](xcp-ng-pools.md));
- the VMs of a **VMware vCenter** ([VMware vSphere](vsphere.md));
- the namespaces of a **Kubernetes cluster** ([Kubernetes clusters](kubernetes.md));
- **physical computers** with the backdafuckup agent on them ([Physical computers](computers.md)).

Administrators connect sources under **Sources**.

## Backup jobs, sessions and restore points

A [backup job](glossary.md#backup-job) says what is backed up, where to and when. Each run of a job is a
[session](glossary.md#session): it takes a snapshot, reads the disks, stores the data and removes the snapshot again.
**History** lists every session with its log.

Each run leaves one [restore point](glossary.md#restore-point) per VM, namespace or computer. The first run reads
everything. Later runs are [incremental](glossary.md#incremental): they read only what changed since the last run.
Still, every restore point is complete on its own; you restore it without the ones before it. The job deletes restore
points that are older than its retention allows.

## Repositories

A [repository](glossary.md#repository) holds the restore points. Data is deduplicated and compressed: a block that is
already stored is not stored again, even if it comes from another VM. A repository can be:
- a directory on the backup server, or on storage attached to a backup proxy ([Repositories](repositories.md));
- an S3 bucket ([S3 repositories](s3-repositories.md));
- several volumes that act as one ([Scale-out repositories](scale-out.md)).

A repository describes itself: after the loss of the backup server, a new installation imports its restore points.

## Backup proxies

A [backup proxy](glossary.md#backup-proxy) reads disks and writes backups for the backup server, close to the data. A
proxy with access to the storage network reads VM disks directly; a repository on a proxy's own storage keeps the
backup data off the backup server. See [Backup proxies](proxies.md).

## Guest agents

The backdafuckup agent in a Windows VM makes backups
[application-consistent](glossary.md#application-consistent): it asks the applications to write everything to disk
before the snapshot. It also backs up SQL Server logs between the image backups, and restores files back into the VM.
See [Guest agents](guest-agents.md).

## Restores

From a restore point you can restore:
- an entire VM, into its original place or as a new VM ([Restore an entire VM](restore-vm.md));
- a VM that runs straight from the backup within minutes ([Instant recovery](instant-recovery.md));
- files and folders ([Files and folders](file-restore.md));
- SQL Server databases, also to a point in time ([SQL Server databases](sql-server.md));
- Active Directory objects ([Active Directory](active-directory.md));
- Kubernetes namespaces, apps and volumes ([Restore Kubernetes namespaces](kubernetes-restore.md)).

## More copies

A copy job copies restore points into a second repository, for example at another site or at an S3 provider
([Backup copy jobs](copy-jobs.md)). Tape jobs write them onto tape ([Tape](tape.md)).

## Who may do what

Every user has a role: Read-only, Restore operator, Operator or Administrator. A role can also hold on some VMs only,
and SQL publishers publish database copies for tests. See [What your role can do](your-role.md).
