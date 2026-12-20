---
audience: [administrator]
group: administration
order: 18
---
# How backups are stored

This page explains what a repository holds and how backdafuckup keeps backups in it: how much space to expect, what to
leave alone, and what you can still do without the backup server. Every file is documented byte by byte in
[the repository format](https://github.com/erSitzt/backdafuckup/blob/main/docs/repository-format.md).

## Blocks, stored once {#blocks-stored-once}

backdafuckup cuts every disk into blocks of the repository's block size: 1 MiB, unless you chose another one (see
[Block size, compression and pack size](repositories.md#block-size-compression-and-pack-size)). Each block is named by a
fingerprint of its content (SHA-256).

- A block that the repository already holds is not stored again, whichever VM, job or restore point it comes from. The
  same operating system in twenty VMs takes the space of about one.
- A block of zeros is not stored at all.
- A block is compressed when that makes it smaller, and stored together with other blocks in pack files of the
  repository's pack file size (64 MiB, unless you chose 256 MiB).

Files backed up one by one (folders of a computer, volumes in Kubernetes) and SQL Server backup files are cut into
blocks the same way.

## Every restore point is complete {#every-restore-point-is-complete}

A restore point lists every block of every disk, not only the changed ones. An incremental backup reads and stores only
what changed since the job's last restore point, and takes the rest of the list from it. So:

- every restore point restores on its own;
- deleting a restore point, the oldest or one in the middle, never breaks another one: there are no chains to merge
  and no full backups to rebuild;
- an active full reads every disk again, but stores only the blocks the repository does not hold yet.

## What the folder of a repository holds {#what-the-folder-holds}

| Folder or file | What it holds |
|---|---|
| `repo.json` | What the repository is: its format, block size, compression and encryption |
| `packs/` | The blocks, in pack files |
| `index/` | Which block is in which pack file |
| `restore-points/` | A folder per VM, computer or namespace, and in it a folder per restore point: its manifest (`manifest.json`), the list of blocks of each disk, the VM's configuration |
| `sql-backups/` | The SQL Server backups, in the same way |
| `incoming/`, `tmp/` | Files being written |
| `chunks/` | Only in older repositories: one file per block (see [Convert an older repository to pack files](repositories.md#convert-an-older-repository-to-pack-files)) |

An S3 repository holds the same objects in its bucket, and also `owner.json`, which names the server or proxy that holds
the repository. In an encrypted repository the names of folders and files are encrypted too: they show neither machines
nor times (see [Encryption](repositories.md#encryption)).

## When a backup counts {#when-a-backup-counts}

A restore point exists once its manifest is written, and that is the last step of a backup. If the backup server or a
proxy stops during a backup, the unfinished restore point is not in the repository. The blocks it wrote stay: the next
backup uses them, or the next cleanup removes them.

## When space comes back {#when-space-comes-back}

Deleting a restore point, by a job's retention or by hand, takes it out of the repository at once. Its blocks stay as
long as another restore point uses them. A **Maintenance** session then removes the blocks that nothing uses any more:

- a pack file that nothing uses is deleted;
- a pack file that is unused for a fifth or more (in an S3 repository for half or more) is rewritten with only the
  blocks still in use;
- the rest of a pack file waits until a later run finds enough of it unused.

backdafuckup starts this cleanup after retention and after you delete restore points. Data written in the last
10 minutes, and data under [Object Lock](s3-repositories.md#object-lock), is never removed. To get the space at once,
see [Remove unreferenced data now](repositories.md#remove-unreferenced-data-now).

## Leave the files alone {#leave-the-files-alone}

- Do not delete, move or change files in a repository. A missing pack file breaks every restore point that uses one of
  its blocks, which can be all of them.
- Keep virus scanners out of the repository's folder: a scanner that locks a file or puts it into quarantine breaks
  backups and restores.
- To move a repository, remove it from the console, copy the whole folder, and add the new path: backdafuckup imports
  it with its restore points (see
  [Remove a repository from the console](repositories.md#remove-a-repository-from-the-console)).

## Without the backup server {#without-the-backup-server}

- Another backdafuckup server adds the repository with its restore points: an encrypted one only with its key (see
  [Add an existing key](keys.md#add-an-existing-key)). If the server's database is lost, this rebuilds the catalog.
- The format is open. An unencrypted repository can be read with a short script, without backdafuckup; the
  [repository format](https://github.com/erSitzt/backdafuckup/blob/main/docs/repository-format.md#reading-a-repository-without-backdafuckup)
  shows one that restores a disk.
