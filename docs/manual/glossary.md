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

## Application-consistent

A backup in which the applications in the VM had written everything to disk when the snapshot was taken.

The guest agent asks Windows (VSS) to freeze the applications for a moment. A restore of such a backup starts like after
a clean shutdown. Compare [crash-consistent](#crash-consistent).

## Backup job

What is backed up, where to and when: a set of VMs, namespaces or computers, a repository and a schedule.

See [Backup jobs](backup-jobs.md).

## Backup proxy

A machine that reads disks and writes backups for the backup server, close to the data.

A proxy can hold repositories on its own storage, so the backup data does not pass the backup server.

## CBT

Changed block tracking: the hypervisor notes which parts of a disk changed since the last backup.

With it, an incremental backup reads only the changed parts. Moving a VM to other storage can reset the tracking; the
next backup then reads the whole disk once.

## Crash-consistent

A backup taken without the applications' help, like pulling the plug.

Most applications and file systems recover from it, but transactions in progress may be lost. Compare
[application-consistent](#application-consistent).

## Incremental

A backup that reads only what changed since the last one.

In backdafuckup every restore point is still complete on its own: you restore it without its predecessors.

## NBD

Network Block Device: the way backdafuckup reads a VM's disks from an XCP-ng host over the network.

## Repository

The place where backups are stored, deduplicated and compressed: a directory on the backup server or on a backup
proxy, an S3 bucket, or several volumes together as a scale-out repository.

## Restore point

The state of a VM, namespace or computer at the time of one backup.

You restore from a restore point: the whole machine, files and folders, databases or directory objects.

## Session

One run of something: a backup job, a restore, a verify or maintenance. **History** lists every session with its log.
