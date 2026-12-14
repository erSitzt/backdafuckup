---
audience: [everyone]
group: reference
order: 100
---
# Glossary

## Active full

A full backup on demand: the job reads every disk completely instead of only what changed.

Use it when you want a new start for a chain, for example after a failed disk or when change tracking was reset. A
normal run reads only the changes; both kinds of restore point are complete on their own.

## API token

A secret that a script or tool sends instead of a password; it acts as the user who created it, with that user's role.

You create tokens under **API Tokens**; a token is shown only once. A metrics token reads the metrics and nothing else.
See [API and API tokens](api.md).

## Application-consistent

A backup in which the applications in the VM had written everything to disk when the snapshot was taken.

The guest agent asks Windows ([VSS](#vss)) to freeze the applications for a moment. A restore of such a backup starts
like after a clean shutdown. Compare [crash-consistent](#crash-consistent).

## Array snapshot

A snapshot that a storage array takes of a whole volume; backdafuckup can read a VM's disks from it, so the VM snapshot
exists only for seconds.

See [Backup from storage snapshots](storage-snapshots.md).

## Backup hooks

Commands that run in a pod before and after its volumes are captured, so that the application writes everything to disk
first.

backdafuckup reads Velero's hook annotations on the pod. See [Kubernetes clusters](kubernetes.md).

## Backup job

What is backed up, where to and when: a set of VMs, namespaces or computers, a repository and a schedule.

See [Backup jobs](backup-jobs.md).

## Backup proxy

A machine that reads disks and writes backups for the backup server, close to the data.

A proxy can hold repositories on its own storage, so the backup data does not pass the backup server. See
[Backup proxies](proxies.md).

## CBT

Changed block tracking: the hypervisor notes which parts of a disk changed since the last backup.

With it, an incremental backup reads only the changed parts. Moving a VM to other storage can reset the tracking; the
next backup then reads the whole disk once.

## Chain

One job's restore points of one VM, computer or Kubernetes namespace, together with that VM's SQL Server backups.

In a scale-out repository a chain lives on one [extent](#extent), because incremental backups reuse the data of the
restore point before them.

## Copy job

A job that copies the restore points of backup jobs into another repository, with a retention of its own.

See [Backup copy jobs](copy-jobs.md).

## Crash-consistent

A backup taken without the applications' help, like pulling the plug.

Most applications and file systems recover from it, but transactions in progress may be lost. Compare
[application-consistent](#application-consistent).

## Extent

One directory of a scale-out repository, on its own volume of the backup server or of a backup proxy.

Jobs write into the scale-out repository, which decides on which extent each chain lives. See
[Scale-out repositories](scale-out.md).

## Guest state file

The file in which Hyper-V keeps a VM's UEFI variables and its vTPM (`.vmgs`).

backdafuckup saves it from the recovery checkpoint, so that a restore gives the VM its Secure Boot keys and boot entries
back. See [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## HotAdd

The way a vSphere backup proxy reads and writes a VM's disks: the disk is attached to the proxy VM while it is read or
written.

Nothing of the disk is copied onto the proxy, but the proxy must see the disk's datastore. See
[VMware vSphere](vsphere.md).

## Host agent

The backdafuckup agent on a Hyper-V host: it takes the checkpoints there and reads and writes the VMs' disks for the
backup server.

It is the proxy agent for Windows; the server installs it over SMB. See [Microsoft Hyper-V](hyper-v.md#host-agents).

## Host object

The entry on a storage array that names a machine's iSCSI initiators. The array presents volumes and snapshots only to
host objects.

See [Storage systems](storage-systems.md).

## Incremental

A backup that reads only what changed since the last one.

In backdafuckup every restore point is still complete on its own: you restore it without its predecessors.

## Instant recovery

Running a VM, or a physical computer as a VM, straight from a restore point within minutes, before anything is copied.

The backup server serves the disks over NFS and keeps the VM's writes apart; **Migrate** moves the VM to production
storage while it runs. See [Instant recovery](instant-recovery.md).

## Key provider

The source of the keys with which vCenter encrypts VMs: a key management server (KMS), or vCenter's own native key
provider.

A vTPM needs an encrypted VM home. A restore brings the vTPM back with its contents only while the key provider still
has the VM's key. See [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## Key ring

The keys with which the backup server encrypts the passwords and secrets it stores.

It lives in the server's data directory. Export it into a file encrypted with a passphrase, or every stored password
must be entered again after a loss of the server. See [Export the key ring](server.md#export-the-key-ring).

## Log chain

The unbroken series of transaction log backups of a SQL Server database since a full backup; with it the database can be
restored to any second.

Another tool's log backup, a restore over the database or a missing log backup breaks it; the next full backup starts it
again. See [SQL Server databases](sql-server.md).

## Managed proxy VM

A backup proxy VM that the backup server deploys in a vCenter itself, when a run finds no proxy that can hot-add the
disks, and removes again when it is no longer wanted.

It runs the Debian cloud image with the proxy agent; nobody needs to install it or log in to it. See
[Managed proxy VMs](vsphere.md#managed-proxy-vms).

## Media pool

The tapes of one library that are used for one purpose, with rules for new sets, retention and encryption.

See [Tape](tape.md).

## Media set

The tapes a media pool writes during one period. Each block of data is written once per set, so a restore needs tapes of
one set only.

A new set starts by the pool's rule (every run, daily, weekly, monthly or never). A closed set is kept for the pool's
retention, then its tapes are used again.

## Mover pod

A short-lived container that backdafuckup starts in a Kubernetes cluster to read or write the data of a volume.

It runs the mover image from your registry and is removed when the session ends.

## NBD

Network Block Device: the way backdafuckup reads a VM's disks from an XCP-ng host over the network.

See [XCP-ng and XenServer pools](xcp-ng-pools.md).

## Node agent

An optional DaemonSet in a Kubernetes cluster that reads pod volumes, and CSI volumes without snapshots, where the
kubelet has mounted them.

It also reports the kubelets' usage numbers. See [Kubernetes clusters](kubernetes.md).

## Object group

A set of VMs, computers and SQL Server instances on which a user can have a role of its own, for example Restore
operator for one team's VMs only.

Members are chosen by hand or found by rules: a name pattern, an XCP-ng tag, a vSphere folder, every VM of a connection,
every computer. See [Users, roles and sign-in](users-and-roles.md).

## Publish

Attaching a SQL Server database straight from a backup to an instance for a while, without copying it first.

Changes go to a temporary overlay and are discarded when the database is unpublished. See
[Publishing SQL Server databases](sql-publishing.md).

## PVC

A PersistentVolumeClaim: a Kubernetes workload's request for a volume. backdafuckup backs up its data together with the
namespace's objects.

The data is read through a CSI snapshot, file by file, or not at all ("objects only"). See
[Kubernetes clusters](kubernetes.md).

## RCT

Resilient change tracking: Hyper-V notes which blocks of a VHDX file changed since a
[reference point](#reference-point).

With it, an incremental backup of a Hyper-V VM reads only the changed blocks. See
[Microsoft Hyper-V](hyper-v.md#what-a-hyper-v-backup-does).

## Recovery checkpoint

A Hyper-V checkpoint made for backups: the VM's disks are frozen at one moment while the VM keeps running.

backdafuckup reads the frozen disks, then turns the checkpoint into a [reference point](#reference-point).

## Reference point

What a recovery checkpoint leaves behind once Hyper-V merged its files back: the mark from which [RCT](#rct) reports
the changes.

It takes no disk space of its own. backdafuckup keeps the one of the newest backup of each VM.

## Repository

The place where backups are stored, deduplicated and compressed: a directory on the backup server or on a backup
proxy, an S3 bucket, or several volumes together as a scale-out repository.

See [Repositories](repositories.md).

## Repository disk

A blank LUN of your storage that a backup proxy prepared as a disk for repositories.

The proxy's agent connects it at boot, formats it and mounts it; nobody has to sign in to the proxy. See
[Backup proxies](proxies.md).

## Restore point

The state of a VM, namespace or computer at the time of one backup.

You restore from a restore point: the whole machine, files and folders, databases or directory objects.

## Retention

How many restore points a job keeps: the newest ones, and optionally the newest one of each of some recent weeks,
months and years.

It counts for each VM, computer or namespace on its own; older restore points are deleted after each run.

## Scale-out repository

Several directory repositories on different volumes that jobs use as one repository.

Each part is an [extent](#extent); data is deduplicated within an extent only. See
[Scale-out repositories](scale-out.md).

## Session

One run of something: a backup job, a restore, a verify or maintenance. **History** lists every session with its log.

See [History and sessions](history.md).

## SQL Server snapshot

A backup method for SQL Server 2022 and later: SQL Server suspends the writes of its databases while the VM snapshot is
taken and records it as a backup.

Its restore points are the base for log backups and for publishing from the **SQL Server** pages; other VMs use
[VSS](#vss). See [Guest agents](guest-agents.md).

## UEFI variables

What the firmware of a UEFI VM keeps between starts: the Secure Boot keys (PK, KEK, db, dbx) and the boot entries.

vSphere keeps them in the VM's NVRAM file, XCP-ng in the VM's configuration, Hyper-V in the
[guest state file](#guest-state-file). backdafuckup saves them with the restore point and writes them back before the
restored VM's first start. See
[Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## VolumeSnapshotClass

The Kubernetes object that tells a CSI driver how to take volume snapshots. backdafuckup backs up a PVC through a
snapshot only when its driver has one.

Create one per CSI driver, with `deletionPolicy: Delete`. See [Kubernetes clusters](kubernetes.md).

## VSS

Volume Shadow Copy Service: the Windows service that asks applications such as SQL Server to write their data to disk
and hold new writes while a snapshot is taken.

The guest agent uses it for application-consistent VM backups and for computer backups. See
[Guest agents](guest-agents.md).

## vTPM

A virtual Trusted Platform Module: it holds keys of the guest, such as those of BitLocker and Windows Hello.

A restore brings its contents back only where the platform still has the key that protects them; otherwise the VM gets
a new, empty vTPM, and BitLocker may ask for its recovery key. See
[Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## WORM

Write once, read many: tape cartridges that cannot be overwritten or erased.

A media pool can take WORM tapes only; backdafuckup never reuses them. See [Tape](tape.md).
