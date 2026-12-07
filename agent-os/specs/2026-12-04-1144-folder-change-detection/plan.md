# Plan: Change detection in folder backups that does not trust timestamps

## Context

A folder backup of a computer takes a file over from the previous restore point when its size, modification time,
change time and file id are the same as then. Windows writes the registry hives (`NTUSER.DAT`, `UsrClass.dat`, the
hives in `System32\config`) and their `.LOG1`/`.LOG2` files without touching any of these. Measured on 2026-12-04:

- **A Windows 11 client:** the hives' modification time stood on the last boot, their logs' on a date two years back. The change time of all of them had not moved for three months. Their content changed every hour: the sequence number in each hive's `regf` header rose between every two backups. `NTUSER.DAT` kept the same size.
- **A lab server:** an incremental folder backup took 24 of 873 files over with old content, all of them hives, hive logs and memory-mapped caches.
- **Change journal numbers:** read through `FSCTL_READ_FILE_USN_DATA` on a handle opened with `FILE_READ_ATTRIBUTES` only, they moved within minutes on all hive files while every timestamp stood still.
- **Image backups:** this product reads every used block and compares by hash, and caught every change.

Disk images are therefore safe; folder backups are not. The requirements catalogue the user keeps for backup
solutions (A1 to A11, test cases P1 to P7) asks for change detection that does not rest on timestamps, size or the
archive bit alone (A1), hives with their logs as of the snapshot (A3), visible fallbacks (A4, A5), a schedulable full
comparison (A7), configurable paths that are always read (A8), a list of the files found changed (A10), and companion
files offered on restore (A11).

## Decisions (user, 2026-12-04)

- **The best and safest variant without a kernel driver**, in layers:
  1. **MFT record stamp:** a file is unchanged only when, besides size, modification time, change time and file id, a digest of its whole MFT record in the snapshot is the same. The record holds the change journal number, all sizes, times and data runs, and a small file's content.
  2. **Always-read list:** the loaded hives (from `hivelist`) with their logs and transaction files, plus masks set per job.
  3. **Periodic full read:** every N days a run reads all files; storage costs little, because unchanged chunks are deduplicated.
  4. **Visible fallbacks:** where the stamp cannot be had, the affected files are read in full, with a warning naming the volume and the reason.
- **Defaults:**
  - Full read every 7 days; 0 turns it off.
  - Always-read masks: `*.ost`, `*.pst`, `*.sqlite`, `*.db`.
- **No archive bit:** clearing it would write to the source, it is shared with every other tool, and it is not needed.
- **No kernel driver:** signing, the crash risk and the full comparison after losing it cost more than they add over layers 1 to 4.
- **Public sources and own measurements only:** no knowledge from other products' binaries.

## Design

### Stamp (agent)

- **Device:** the agent opens the shadow copy's volume device it already reads from.
- **NTFS:** for each file it asks `FSCTL_GET_NTFS_FILE_RECORD` with the file id from the directory listing.
  - The answer must be that record: same record number and sequence.
  - A record whose attribute list points to extension records also takes those in.
  - The digest (SHA-256, first 16 bytes) is taken over the record with fields that change without the file changing set to zero: the last access time in `$STANDARD_INFORMATION` and in each `$FILE_NAME`.
- **ReFS:** the stamp is the file's change journal number (`FSCTL_READ_FILE_USN_DATA`, 128-bit ids), together with the journal id of the volume.
- **FAT and anything else:** no stamp. The volume's files are compared by size and times only, and the log warns once per volume and run.
- **Kind and identity per tree:** the tree records the stamp kind (`ntfs-record-v1`, `usn-v1`, none) and the volume's identity (volume serial number; for `usn-v1` also the journal id). A previous tree with another kind or identity is not trusted: the run reads every file of that volume and says why.

### Formats

- **Listing:** `BDTL` v2 adds an optional 16-byte stamp per file entry, flagged by a new entry flag. A listing without stamps stays v1, byte for byte, so other trees (Kubernetes) keep their listings and their deduplication. The reader takes v1 and v2.
- **Tree stream:** a new record `M` (stamp) after a file's start; announced by the agent capability `machine-tree-stamps-v1`. Older agents keep sending no stamps.
- **Previous tree:** `BDFUPRV2` adds the stamp per file and the tree's stamp kind and identity in its header. The server sends v2 only to agents with the capability.
- **Manifest:** `ManifestFileTree` gets `ChangeDetection` (stamp kind, identity) and `AllReadUtc` (when a run last read all its files, for every reader).

### Always-read list

- **Hives:** the agent reads `HKLM\SYSTEM\CurrentControlSet\Control\hivelist` when the snapshot is taken, maps each `\Device\HarddiskVolumeN\…` path to its volume and path, and adds:
  - the hive;
  - its `.LOG`, `.LOG1` and `.LOG2`;
  - the files of its transaction log (`<hive>{<guid>}.TM.blf`, `…TMContainer*.regtrans-ms`).
- **Job masks:** new job setting "Always read" with the defaults above. They match the file name or a path below a chosen folder, as the exclude masks do.
- **Content:** these files are read in full on every run; their chunks still deduplicate.

### Periodic full read

- **Setting:** "Read all files every (days)", 7 by default, 0 for never.
- **Decision:** the server decides per tree from the manifest of the previous restore point (when all files were last read). It then sends no previous tree, so the agent reads every file.
- **Log:** says "every file is read (the periodic full read, last 2026-11-27)".

### Log, list and restore

- **Log:** per volume, the files read and why: new, metadata changed, record changed, always-read list, full read, no stamp.
- **Changed files (A10):** the restore point's tree diffed with its predecessor's (content references that differ), served by an endpoint and shown in the file browser as "Changed since the previous restore point". Nothing extra is stored.
- **Companions (A11):** restoring a hive in the file browser offers its `.LOG1`/`.LOG2` and transaction files; a SQLite database its `-wal`, `-shm` and `-journal`.

### Docs

- **Manual (`computers.md`):** "How changes are found", per mode:
  - images: every used block read and compared by hash;
  - folders: the four layers;
  - the settings and the warnings.
- **Internals:** formats, stamp, fallbacks.

## Tasks

### Task 1: Save spec documentation

`agent-os/specs/2026-12-04-1144-folder-change-detection/` with `plan.md`, `shape.md`, `standards.md` and
`references.md`, plus a roadmap item under Computer backup. Commit.

### Task 2: P1 — stamps

- **Work:**
  - formats (`BDTL` v2, `M`, `BDFUPRV2`, manifest);
  - the agent's stamp source (NTFS record, ReFS journal number, none) and its compare;
  - the server passing stamps through, and the fallbacks with warnings;
  - the log counts by reason.
- **Tests:**
  - listing v1/v2 round trip, with v1 bytes unchanged without stamps;
  - record digest masking on built records;
  - an old agent gets no stamps;
  - a changed identity reads all files;
  - the fake agent's stamps: a file whose stamp changed, with the same size and times, is read again.

### Task 3: P2 — always-read list and periodic full read

- **Work:**
  - `hivelist` mapping with companions;
  - the job settings "Always read" and "Read all files every (days)": API, console, defaults, manual;
  - the server's decision and the log line.
- **Tests:**
  - a masked file is read every run;
  - the full read after N days;
  - 0 turns it off.

### Task 4: P3 — changed files and companions

- **Work:**
  - the diff endpoint and its view in the file browser;
  - companion offers on restore.
- **Tests:**
  - the diff lists exactly the changed files;
  - restoring `NTUSER.DAT` offers its logs.

### Task 5: Live tests and wrap-up

- **Lab server and a Windows client**, the catalogue's tests:
  - P1: `reg add`, incremental backup, restore hive and logs, `reg load`;
  - P2: content changed, time set back;
  - P3: a container with kept time, simulated by a program that sets the time back on its handle;
  - P4: replaced by an older file;
  - P5: an open SQLite database written to, then `PRAGMA integrity_check`;
  - P6: fallback, a previous tree without stamps;
  - P7: folder against image.
- **Wrap-up:** runbook rows, roadmap "done", deploy.

**For each task:** full suite green (niced), scan for internal names, commit, deploy when idle. Nothing pushed.

## Verification

- **Unit and integration tests** as listed per task.
- **Live:** P1 to P5 pass in folder mode on both machines, and P6 shows the warning. The sequence numbers of the hives in the restore points rise from run to run.

## Status

Done 2026-12-07: P1 stamps `2d37d6d`, P2 always-read list and periodic full read `ba63742`, P3 changed files and
companions `dd8bbb7`; live checks P15–P22 in `docs/lab-runbook.md`. Deviations from the plan above:

- **Tree stream:** the stamp travels in new records instead of an `M` after a file's start: `G` (a file read, with why
  and its stamp), `T` (unchanged, with its stamp) and `N` (how the volume's files are compared, with a warning or note).
- **Full read:** decided from `AllReadUtc` on every tree of the manifest (when the run that took no file over started),
  with two hours of slack; a tree that has none counts as due.
- **Log:** without a previous tree the per-reason line is left out; the line before it says why every file is read.
