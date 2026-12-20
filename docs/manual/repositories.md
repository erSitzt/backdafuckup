---
audience: [administrator]
group: administration
order: 10
---
# Repositories

A [repository](glossary.md#repository) is where backdafuckup stores backups: deduplicated, compressed, and every
[restore point](glossary.md#restore-point) complete on its own. Backup jobs write into a repository; copy jobs and tape
jobs copy from it; every restore reads from it. How the data is kept there is explained in
[How backups are stored](how-backups-are-stored.md).

This chapter is for administrators. You need:
- the Administrator role to add, change and remove repositories (operators can import restore points that are missing
  in the console);
- a volume for the backups: on the backup server, on a [backup proxy](glossary.md#backup-proxy), or a bucket on
  S3-compatible object storage.

## Kinds of repositories

| Kind | Where the data lies | Read more |
|---|---|---|
| Directory on the backup server | A volume mounted on the backup server, for example an iSCSI or FC LUN | [Add a directory repository](#add-a-directory-repository) |
| Directory on a backup proxy | A volume of the proxy's machine, for example a repository disk | [Add a repository on a backup proxy](#add-a-repository-on-a-backup-proxy) |
| S3 object storage | A folder of a bucket, in your data center or at a provider | [S3 repositories](s3-repositories.md) |
| Scale-out | Several directories on different volumes, used as one repository | [Scale-out repositories](scale-out.md) |

A repository describes itself. When you add a directory or a bucket's folder that already holds a backdafuckup
repository, it is imported together with its restore points. This is how you bring repositories back after the backup
server or its database was lost (see [Restore the server after a loss](server.md#restore-the-server-after-a-loss)).

## What the page shows

Open **Backup Infrastructure → Repositories**.

![Backup Repositories: a directory on the backup server and an S3 bucket, with space, restore points and storage](images/repositories.png)

- The tiles at the top count the repositories, the used space of those with a limit, the restore points, and what
  **Needs attention**.
- The filter buttons show one kind: **All**, **On the server**, **On proxies**, **S3**, **Scale-out**, or only what
  **Needs attention**: repositories that are offline, 80 % full or more, in maintenance, or still store one file per
  chunk.
- Each kind has its own table. **State** says whether the repository is online. **Space** shows the free space of its
  volume (or its quota on S3). **Restore points** counts them with the size of the disks they hold. **Storage** says how
  the repository keeps its data: **Pack files**, or **One file per chunk** for an older repository (see
  [Convert an older repository to pack files](#convert-an-older-repository-to-pack-files)).
- The name opens the repository's own page (see [Open a repository](#open-a-repository)).
- The number of restore points opens **Backups** with only this repository's backups; for a scale-out repository, those
  of all its extents. **Backups in this repository** in the row's menu does the same.
- The menu (**⋮**) at the end of each row holds the actions described below.

## Open a repository

Select a repository's name, or **Open** in its menu (**⋮**). Everyone with a global role sees the page. A scale-out
repository has a page of its own with the same contents (see [The scale-out page](scale-out.md#the-scale-out-page)); an
extent opens its scale-out repository.

- The tiles show:
  - the free space;
  - the restore points, with the objects they belong to and the SQL Server backups;
  - what the backups stored (≈, after deduplication and compression);
  - the data reduction: the size of the backed-up disks divided by what they stored.
- Below follow the path or bucket, who holds the repository, its storage format and block size, its encryption, and
  its last maintenance session.
- **Contents** lists the repository's backups by **backup job**, then by **copy job**, then **Without job** (restore
  points of deleted jobs, or brought back from tape). Each job lists its VMs, computers and namespaces with:
  - their restore points (and SQL Server backups);
  - what they stored, and their share of the repository;
  - their oldest and newest restore point.

  Select a job's name to fold it up.
- **Show in Backups** in a row's menu (**⋮**) opens **Backups** with only that job or object of this repository. There
  you restore, verify or delete single restore points.
- At the top, **Backups** opens all of the repository's backups, **Import missing restore points** imports what the
  catalog lacks (see [Import restore points missing in the catalog](#import-restore-points-missing-in-the-catalog)),
  and **Remove unreferenced data now** starts a cleanup (see
  [Remove unreferenced data now](#remove-unreferenced-data-now)).

## Prepare a volume on the backup server

Give the repository a volume of its own: a local disk array, or a LUN of your storage over iSCSI or Fibre Channel.
Backups fill a volume over time; plan for the retention you want, and watch the free space (see
[Monitoring with Prometheus](monitoring.md)).

On Linux, the service runs as the user `backdafuckup` and may write only to the directories its systemd unit allows.
The unit that comes with backdafuckup allows `/mnt/backup`. For another mount point:

1. Mount the volume at a fixed mount point, for example with an entry in `/etc/fstab`.
2. Let the service user write there:

   ```bash
   sudo chown backdafuckup:backdafuckup /srv/backup2
   ```

3. Allow the service to write there. Run `sudo systemctl edit backdafuckup` and add:

   ```ini
   [Service]
   ReadWritePaths=/srv/backup2
   ```

4. Restart the service while no session runs (**Home** shows what is **Running now**):

   ```bash
   sudo systemctl restart backdafuckup
   ```

On Windows, the service runs as Local System and can write to every local volume. Give the volume a drive letter
that stays, for example `E:`.

## Add a directory repository

You need the Administrator role.

1. Open **Backup Infrastructure → Repositories** and select **Add repository**.
2. Choose **Directory**.
3. **Name:** a name for the repository. Jobs and logs show it.
4. **On:** keep **this backup server**.
5. **Path:** the full path of the directory, for example `/mnt/backup/repo1` or `E:\backup\repo1`. backdafuckup creates
   the directory if it does not exist. A directory that already holds a repository is imported with its restore points.
6. **Block size:** keep **1 MiB (recommended)** unless you have a reason (see below).
7. **Compression level:** keep 3. 0 turns compression off; higher levels store less and take more processor time.
8. **Pack file size:** keep **64 MiB (recommended)**. Choose 256 MiB for a repository that you copy to tape or keep on
   network storage, 16 MiB for a small repository.
9. **Max concurrent tasks:** how many disks may be written into the repository at the same time, by all jobs together
   (default 4). A disk over the limit waits for a free slot, and its session log says so. Lower it for a slow volume;
   how many VMs and disks one job reads at the same time is set in the job under **Transport and performance**.
10. **Encryption:** **None**, or a key of the [key list](keys.md) (see [Encryption](#encryption)).
11. Select **Add**.

The repository appears under **On the backup server**. Choose it as the **Backup repository** of a job
([Create a backup job](backup-jobs.md#create-a-backup-job)).

### Block size, compression and pack size

These three settings are written into the repository when it is created and cannot change later. When you import an
existing repository, its own settings apply and the values in the form are ignored.

- **Block size** is the size of the pieces the disks are cut into. Smaller pieces find more duplicate data but make more
  pieces to keep track of; larger pieces suit large disks that change little. Use the same block size for all your
  repositories: a copy job, the extents of a scale-out repository, and a copy brought back from tape all need the same
  block size in source and target.
- **Compression level** is a number from 0 to 19.
- **Pack file size** is the size of the files in which the pieces are stored together. Fewer, larger files are faster to
  copy to tape and to network storage.

## Add a repository on a backup proxy

A repository can live on a backup proxy instead of the backup server. The proxy's agent then holds the repository, and
the server reaches it through the proxy. When that proxy can read a VM's disks itself, the backup runs on the proxy and
its data does not pass the backup server.

You need:
- the Administrator role;
- a proxy that is online and shows **Repositories** in its **Can** column under **Backup Infrastructure → Backup
  Proxies** (see [Backup proxies](proxies.md));
- a volume on the proxy's machine. On Linux, the easiest way is a
  [repository disk](proxies.md#repository-disks) that the proxy prepares itself. Another directory on a Linux proxy
  needs the same permission as on the backup server: run `sudo systemctl edit backdafuckup-proxy` on the proxy and add
  `ReadWritePaths=` with the directory under `[Service]`, then restart the proxy service. On Windows, any local volume
  works, for example `R:\repo1`.

Steps:

1. Select **Add repository** and choose **Directory**.
2. **Name:** a name for the repository.
3. **On:** choose the proxy. Only proxies that can hold repositories are listed.
4. **Path on the proxy:** the full path on the proxy's machine. If the proxy has repository disks, they show as chips
   below the field: select one to take its path.
5. Set **Block size**, **Compression level**, **Pack file size** and **Encryption** as for a directory on the server.
6. Select **Add**.

The repository appears under **On backup proxies**, with the proxy's name. What you should know:

- While the proxy is offline, its repositories are offline too: backups into them fail with the reason, and nothing can
  be restored from them. They come back when the proxy reconnects.
- Restores, verify and the cleanup of unused data work as for a repository on the server. Restores read through the
  network between the server and the proxy.
- A proxy that holds repositories cannot be removed. A new install token for it takes its repositories offline until
  the agent is installed again.
- Network ports for backups that go from proxy to proxy or that the proxy reads over NBD:
  [Repositories on a proxy](proxies.md#repositories-on-a-proxy).

## Encryption

A repository of any kind can be encrypted with a key of the [key list](keys.md). You choose the key under
**Encryption** when you add the repository; it cannot change later. The files of an encrypted repository show only
their sizes and how many there are:

- the data, the manifests, the disk indexes and the metadata are encrypted (AES-256-GCM);
- the names of folders and files name neither machines nor times;
- the pieces of data are stored under keyed names, so nobody can test whether a known file is in the repository.

The list shows **encrypted** and the key's fingerprint under **Storage**, for S3 under **Protection**.

What you should know:

- Restores, verify, copy jobs, tape jobs and the cleanup work as before. A copy into a repository without encryption,
  and a tape job into a pool without encryption, store the data there unencrypted; their forms and session logs warn.
- An existing repository cannot be encrypted afterwards. To encrypt its restore points, add an encrypted repository and
  copy them into it with a [backup copy job](copy-jobs.md).
- A backup proxy needs an agent that can hold encrypted repositories; an older agent is refused with the reason.
- A restore from tape unpacks the restore point into a cache on the server's disk, which is not encrypted.
- Another server adds an encrypted repository only with its key (see [Add an existing key](keys.md#add-an-existing-key)).
  Without it, the repository is refused with the fingerprint of the key it needs.

## Keep a second copy

A repository is one copy of your backups. Losing its volume loses its restore points. Keep a second copy elsewhere:
- copy restore points into another repository (another volume, another building, S3) with a
  [backup copy job](copy-jobs.md);
- write them to [tape](tape.md).

## Delete backups from a repository

Delete all restore points of a job, of one VM, computer or namespace of a job, or all backups without a job, from one
repository at once. You need the Administrator role. Deleted backups cannot be restored or brought back.

1. Open the repository (see [Open a repository](#open-a-repository)).
2. Under **Contents**, open the menu (**⋮**) of the job, or of the object in it, and select **Delete from disk…**.
3. The preview shows how many restore points and SQL Server backups go and about how much they stored. Under
   **Kept**, it names those that stay and why: an instant recovery runs from them, or they are immutable
   ([Object Lock](s3-repositories.md#object-lock)).
4. Select **Delete…**; the button names what goes.

The backups leave the lists at once. A **Maintenance** session of the repository (one per extent of a scale-out
repository) deletes them and then removes the data no other backup uses. It starts when no backup runs. Its log names
each deleted restore point, the SQL Server backups per VM, and those kept because a session started using them
meanwhile. If the backups changed since the preview, nothing is deleted and the preview shows the new numbers.

If you stop the session, the backups it has not deleted yet are back in the lists; its summary says how many. If the
backup server stops meanwhile, they stay marked and are deleted when it starts again.

SQL Server backups go only when no job keeps them any more: those under **Without job**, and those of a removed copy
job. The SQL Server backups of an existing job stay and follow its retention (see [SQL Server backups](sql-server.md));
the preview says so.

## Import restore points missing in the catalog

The console keeps a catalog of every restore point. If a repository holds restore points the catalog does not know,
import them. This happens when the backup server's database was restored from an older backup, or when you brought a
repository's files back yourself.

You need the Operator role.

1. Open **Backup Infrastructure → Repositories**.
2. Open the repository's menu (**⋮**) and select **Import restore points missing in the catalog**.

backdafuckup reads the repository (each extent of a scale-out repository, except those in maintenance) and adds every
restore point and SQL Server backup that is missing. Copies of restore points that the catalog already knows in another
repository are left out. A message says how many were imported, or that nothing was missing, and how many copies were
left out.

## Remove unreferenced data now

When restore points are deleted, their data stays in the repository until a cleanup removes what no restore point uses
any more. backdafuckup runs this cleanup by itself after a job's retention deleted restore points and after you delete a
restore point. Run it by hand when you need the space at once, for example after deleting many restore points.

You need the Administrator role.

1. Open the repository's menu (**⋮**) and select **Remove unreferenced data now**.
2. The console opens the session. It shows in **History** as a **Maintenance** session.

Backups and restores go on while it runs. For a scale-out repository, one session runs per extent. Pack files that are
still partly used are rewritten only when enough of them is unused; the rest of their space is freed by a later run.

## Convert an older repository to pack files

Repositories made by older versions of backdafuckup store each piece of data in a file of its own. **Storage** then says
**One file per chunk**, and the repository is listed under **Needs attention**. Millions of small files make cleanups,
verify, copies and tape jobs slow. Convert such a repository to pack files.

You need the Administrator role.

1. Open the repository's menu (**⋮**) and select **Convert to pack files…**.
2. Read the message and select **Convert**.

New backups write pack files at once and reuse the data that is there. The existing data is packed in maintenance runs
of up to four hours each, newest restore points first, while backups go on. Until it is done, **Storage** says "packing
old chunks", and the menu offers **Continue packing old chunks** to start the next run at once.

> [!WARNING]
> There is no way back. After the conversion, only versions of backdafuckup that know pack files can open the
> repository.

## Remove a repository from the console

Removing a repository takes it and its restore points out of the console. The data on its volume, or in its bucket, is
kept. Add the same path again later to import the repository with its restore points.

You need the Administrator role.

1. Change or delete the backup jobs and copy jobs that write into the repository.
2. Open the repository's menu (**⋮**) and select **Remove from the console (data is kept)**.
3. Select **Remove**.

The console refuses while SQL Server databases from the repository are published, restored or exported, and while file
browsers are open on its restore points. Unpublish or close them first. A repository on a proxy is closed on the proxy;
its directory stays there. To remove an extent of a scale-out repository, see
[Remove an extent](scale-out.md#remove-an-extent); a scale-out repository goes with its extents (see
[Remove a scale-out repository](scale-out.md#remove-a-scale-out-repository)).
