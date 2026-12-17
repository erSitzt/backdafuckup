---
audience: [administrator, operator]
group: back-up
order: 30
---
# Backup copy jobs

A [copy job](glossary.md#copy-job) copies the restore points of backup jobs into another repository: other storage in
the same building, a repository on a backup proxy at another site, or an S3 repository at a provider on the internet.
The copies have a retention of their own, and every kind of restore works from them.

You need the Administrator role to create, change and remove copy jobs, and the Operator role to run one. You also need
a second repository besides the one the backup jobs write to (see [Repositories](repositories.md) and
[S3 repositories](s3-repositories.md)).

## Create a copy job

1. Open **Backup Jobs** and, under **Copy jobs**, select **New copy job**.
2. Enter a **Name** and, if you like, a **Description**.
3. In **Copy the restore points of**, choose one or more backup jobs. VMs, computers and Kubernetes namespaces work
   alike.
4. In **Into repository**, choose the target (see [The target repository](#the-target-repository)).
5. Leave **With their SQL Server log and full backups, for point-in-time restores from the copies** on, so that
   point-in-time restores of SQL Server databases also work from the copies.
6. Choose when it copies (see [When a copy job runs](#when-a-copy-job-runs)).
7. Set what it keeps: **Restore points**, and **Weekly**, **Monthly** and **Yearly** (see
   [What a copy job keeps](#what-a-copy-job-keeps)).
8. Leave **Enabled** on and select **Save**.

### The target repository

The target must be another repository than those the backup jobs write to, and it must have the same block size: a copy
keeps its chunks. A scale-out repository is fine; choose the scale-out repository, not one of its extents. The copies of a
VM stay on one extent while it can take them.

Once a copy job has copies, its target cannot change. For another target, create a new copy job.

### Encrypted repositories

Copies go between encrypted and unencrypted repositories in both directions: the source decrypts, the target encrypts
with its own key. A copy from an [encrypted repository](repositories.md#encryption) into one without encryption stores
the data there unencrypted; the form and the session log warn. To encrypt existing backups, copy them into a new
encrypted repository.

## When a copy job runs

Under **When**, choose:
- **Right after each run of a backup job (and its SQL Server backups):** the copy job starts after every run of its
  backup jobs, also after a failed one, which may have saved some VMs, and after SQL Server backups that saved something.
  Several runs in a short time become one copy.
- **On a schedule:** **Schedule** daily or weekly, **At (HH:mm)**, and for weekly the days.

A copy job with work left, because its target was offline or a copy failed, starts again on its own every hour. The
intervals are set in the [configuration reference](configuration.md).

**Only in a time window:** copies run only in the hours **From (HH:mm)** to
**To (HH:mm)** on the chosen days. An end before the start means the next day. Outside the window, a copy job waits.
At the end of the window, a running copy pauses; the next start of the window continues it without sending again what
already arrived.

**Time zone** counts for the schedule, the window, and the weekly, monthly and yearly copies.

**Speed limit (MB/s)** limits the bandwidth of the copy job's session. It counts the data as stored, that is
compressed.

## What a copy job keeps

The copies have their own retention, independent of the backup job's, by the same rules as backup jobs (see
[Retention](backup-jobs.md#retention)):
- **Restore points:** the newest copies of each VM, computer or namespace;
- **Weekly**, **Monthly** and **Yearly:** besides them, the newest copy of each of that many recent weeks, months and years.

Only restore points that this retention keeps are copied. A first run of a copy job that keeps 7 copies of a backup job
with 30 restore points copies the newest 7 (and the weekly, monthly and yearly ones), not all 30.

A restore point that the backup job deletes stays as a copy. One that was deleted before it could be copied is named in
the session log.

With **With their SQL Server log and full backups, for point-in-time restores from the copies**, the copy job
also copies the SQL Server backups that the copies' point-in-time window needs: from the oldest of the newest copies on,
plus the full backup before it. A point-in-time restore takes each backup from the original while it exists, otherwise
from a copy. It still works after the backup job has deleted the originals.

## What a copy is

A copy is a restore point of its own in the target repository, from the time of the original. It belongs to no backup
job: the backup job's retention, its next incremental backup and tape jobs ignore it. Deleting a copy never touches the
original.

**Backups & Restore** shows the copies of a copy job as a block of their own, and each copy with the chip **copy**.
Restore from a copy as from any restore point (see [Restore](restore.md)).

## How the data travels

- Only the chunks the target does not have are sent, compressed as they are stored, and checked where they arrive.
- Each copy is verified where its repository is (on its proxy, for a repository on a proxy). A copy that does not verify
  is deleted. A restore point that fails three times is left out with a warning.
- The way is chosen per pair of repositories, and the session log names it ("Copies from … into … go …"):
  - On the proxy: when one proxy holds both repositories, it copies between them itself.
  - From proxy to proxy: when the source is on one proxy and the target on another, and the source's proxy reaches the
    target's proxy on its data port (see [Requirements and network ports](requirements.md)). The chunks pass neither the
    backup server nor its network.
  - Through the backup server: in every other case. A repository on a proxy at another site is reached over that proxy's
    own connection to the server, so no port has to be opened at the remote site.
- If the direct way between two proxies fails, the log warns and the rest goes through the backup server.

What an interrupted copy sent is used by no restore point yet. The automatic cleanup of the target repository therefore
waits a few days for interrupted copies to be finished (see [configuration reference](configuration.md)).

## Run a copy job now

You need the Operator role.

1. Open **Backup Jobs**.
2. Under **Copy jobs**, select the play button of the copy job (**Run now**).

The session opens. The list of copy jobs shows when each one runs, its last result, and under **Waiting** how many
restore points are still to be copied and since when. Runs are sessions of the kind "Backup copy" in **History**.

## Change, pause or remove a copy job

You need the Administrator role.

1. Open **Backup Jobs** and, under **Copy jobs**, select **Edit** in the copy job's menu (**⋮**). The copy job's name
   opens its last run, as for a backup job.
2. Change the settings, or turn off **Enabled** to pause it.
3. Select **Save**.

To remove a copy job, open it, select **Remove** and confirm with **Remove**. A copy job that is queued or running cannot
be removed; stop its session first. Its copies stay: they are listed as copies of a removed copy job until they are
deleted.
