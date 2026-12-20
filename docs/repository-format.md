# backdafuckup repository format

How backdafuckup keeps backups in a repository: a directory on the backup server, a directory on a backup proxy, or a
folder in an S3 bucket. This document is enough to understand what lies where, to check a repository by hand, and to
read a disk back without the backup server, its database or this program (see
[Reading a repository without backdafuckup](#reading-a-repository-without-backdafuckup)). Tapes have a format of their
own: [tape-format.md](tape-format.md). How the server uses repositories (adding, converting, scale-out, proxies) is in
[internals.md](internals.md#repositories).

Conventions:

- Integers in binary structures are **big-endian**, with no padding or alignment.
- Ids and hashes in file names and JSON are **lowercase hex**. GUIDs in file names are 32 hex digits without dashes;
  GUIDs written as 16 bytes are in RFC 4122 byte order (big-endian), as `uuid.UUID(bytes=…)` in Python reads them.
- JSON files are UTF-8 with camelCase names. Members without a value are left out. Enums are written as their names
  (`"Incremental"`, `"Cbt"`).
- Every reader refuses a version newer than it knows, and changes nothing.

The examples come from a sample repository made with the repository code: a VM `app-01` (`vm-1042`) with one 4.5 MiB
disk, backed up on Monday (full) and on Tuesday (incremental, one chunk changed).

## Contents

- [At a glance](#at-a-glance)
- [Repository formats](#repository-formats)
- [Directory layout](#directory-layout)
- [repo.json](#repojson)
- [Chunks](#chunks)
- [Chunk records (BDCK)](#chunk-records-bdck)
- [Pack files (BDPK)](#pack-files-bdpk)
- [The pack index (BDPI)](#the-pack-index-bdpi)
- [Format 1: one file per chunk](#format-1-one-file-per-chunk)
- [Restore points](#restore-points)
- [Incremental backups and deduplication](#incremental-backups-and-deduplication)
- [File trees (BDTL)](#file-trees-bdtl)
- [SQL Server backups](#sql-server-backups)
- [Writing, committing and deleting](#writing-committing-and-deleting)
- [Garbage collection](#garbage-collection)
- [Encryption](#encryption)
- [S3 repositories](#s3-repositories)
- [Copies, proxies, scale-out and tape](#copies-proxies-scale-out-and-tape)
- [Reading a repository without backdafuckup](#reading-a-repository-without-backdafuckup)
- [Versions, limits and constants](#versions-limits-and-constants)

## At a glance

```mermaid
flowchart LR
    disk["Disk of a VM<br/>(or a file, or a SQL Server backup file)"]
    chunk["Chunks<br/>1 MiB each"]
    record["Chunk record (BDCK)<br/>16-byte header + zstd data"]
    pack["Pack file (BDPK)<br/>about 64 MiB of records"]
    pindex["Pack index (BDPI)<br/>chunk id → pack, offset"]
    didx["Disk index (BDIX)<br/>one chunk id per MiB of the disk"]
    manifest["manifest.json<br/>the restore point"]

    disk -->|"cut at fixed offsets"| chunk
    chunk -->|"id = SHA-256 of the data,<br/>compressed"| record
    record -->|"appended once"| pack
    pack -.->|"listed in"| pindex
    chunk -->|"id per position"| didx
    didx -->|"named and hashed in"| manifest
```

Five ideas carry the whole format:

1. **Content addressed.** A chunk's id is the SHA-256 of its data. A chunk is stored once, however many disks, VMs and
   restore points hold it: deduplication covers the whole repository.
2. **Every restore point is complete.** Its disk index names every chunk of the disk, not only the changed ones. An
   incremental backup reads and stores only what changed and takes the rest of the list from the previous restore
   point. There are no chains: deleting any restore point never breaks another one.
3. **Written once.** Chunk records are appended to packs, and a sealed pack never changes. Garbage collection deletes
   packs, or copies the records still in use into new packs and deletes the old ones.
4. **The manifest is the commit.** A restore point exists exactly when its `manifest.json` exists. Everything it refers
   to is on disk (and synced) before the manifest is written.
5. **Self-describing.** `repo.json` and the files are enough. The server's catalog can be rebuilt by adding the
   repository to another installation, which imports its restore points.

| Term | Meaning |
|---|---|
| chunk | A piece of data (a disk's, a file's, a SQL Server backup file's) of the repository's chunk size, the last one of a stream shorter |
| chunk id | SHA-256 of the chunk's uncompressed data, 32 bytes. All zeros means "a chunk of zeros" |
| chunk record | A chunk as stored: 16-byte `BDCK` header, then the data, zstd-compressed or not |
| pack | A file of many chunk records with a list of them at its end (`BDPK`) |
| index segment | A file of the pack index: which chunk is in which pack at which offset (`BDPI`) |
| object | A restore point or a SQL Server backup: a directory with a manifest and its files |
| manifest | `manifest.json` of an object: what it is and which files belong to it |
| disk index | An object's list of chunk ids for one disk, memory image or file (`BDIX`) |
| file tree | A volume backed up file by file: directory listings (`BDTL`) and file contents as chunks |
| blob | A small file of an object, zstd-compressed (`*.zst`): VM configuration, guest facts, VSS documents |

## Repository formats

`formatVersion` in `repo.json` says which of three formats a repository has.

| Format | Chunks | Made by | Read by |
|---|---|---|---|
| 1 | One file per chunk under `chunks/` | Versions before pack files (November 2026) | All versions |
| 2 | Pack files under `packs/` with the index under `index/` | Every new repository since pack files | Versions that know pack files; older ones refuse it ("Repository format version 2 is not supported") |
| 3 | As format 2, plus the features named in `features` | New repositories that are encrypted, or S3 repositories with Object Lock | Versions that know every listed feature; an unknown feature is refused |

A format 1 repository can be converted to format 2 (*Convert to pack files…*, see
[internals.md](internals.md#repository-format-and-pack-files)). Until all its chunks are packed, it holds both: packs,
and chunk files not packed yet. There is no way back.

## Directory layout

```text
<repository>/
├── repo.json                         what the repository is: format, chunk size, compression, encryption
├── .owner.lock                       empty; held open (exclusively) by the process that owns the repository
├── packs/                            sealed packs (formats 2 and 3)
│   ├── 8a/
│   │   └── 8a37c8aa24a542b28087689008103fd6.pack     name: a random id; the folder: its first 2 hex digits
│   └── dd/
│       └── dde25c1e1a6847ef97b2c439c6e9849f.pack
├── incoming/                         packs being written
├── index/                            the pack index: which chunk is in which pack
│   ├── B-00000000000000000040.bdpi   base segment (the newest one counts)
│   └── D-00000000000000000041.bdpi   delta segments written after it
├── chunks/                           format 1 only (and converted repositories until they are packed)
│   └── 9f86/
│       └── 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08
├── restore-points/
│   └── vm-1042/                      the VM's id (see below)
│       ├── 20261214T013000Z_01a2722bc1c07dfab16980841c9437c8/   Monday: time the write began + restore point id
│       │   ├── manifest.json         the commit point
│       │   ├── disk-scsi0_0.idx      chunk ids of disk scsi0:0
│       │   └── vm-metadata.zst       the VM's configuration
│       └── 20261215T013000Z_01a277521dc07d31abc75c379cf4b67f/   Tuesday
│           └── …
├── sql-backups/
│   └── vm-2001/
│       └── 20261215T120000Z_01a27a11…/
│           ├── manifest.json
│           └── file-<key>.idx        chunk ids of one .bak or .trn file
└── tmp/                              staging for atomic writes; emptied when the repository opens
```

| Path | What | Details |
|---|---|---|
| `repo.json` | The repository's description, written once at creation | [repo.json](#repojson) |
| `.owner.lock` | Never written; opened with exclusive sharing while a process owns the repository. A second process gets "The repository '…' is in use by another process." | |
| `packs/<hh>/<id>.pack` | Sealed packs. `<id>` is a random GUID (32 hex), `<hh>` its first two digits. Files with other names are ignored. | [Pack files](#pack-files-bdpk) |
| `incoming/<id>.pack` | Packs being written. After a crash, their complete records are kept (see [recovery](#recovery-when-a-repository-opens)). | |
| `index/B-<seq>.bdpi`, `index/D-<seq>.bdpi` | Base and delta segments of the pack index. `<seq>` has 20 digits; base and deltas share one counter. | [The pack index](#the-pack-index-bdpi) |
| `chunks/<hhhh>/<id>` | Format 1: one chunk record per file, named by the chunk id (64 hex); the folder is its first 4 digits | [Format 1](#format-1-one-file-per-chunk) |
| `restore-points/<vm>/<time>_<id>/` | A restore point | [Restore points](#restore-points) |
| `sql-backups/<vm>/<time>_<id>/` | A SQL Server backup object (the backups of one instance from one run) | [SQL Server backups](#sql-server-backups) |
| `tmp/` | Files being written before they are renamed into place | |

**Object directories.** `<vm>` is the VM's id (vSphere `vm-1042`, an XCP-ng or Hyper-V VM's UUID, a computer's or a
Kubernetes namespace's id) with every character other than `A–Z a–z 0–9 - .` replaced by `_`. `<time>` is the UTC time
the write of the object began (`yyyyMMddTHHmmssZ`), not necessarily the restore point's `createdUtc`. `<id>` is the
object's id; a reader takes it from the text after the last `_`. In an encrypted repository both names are
[encrypted](#names).

## repo.json

The sample repository's description (format 2):

```json
{
  "formatVersion": 2,
  "packs": {
    "targetSize": 67108864
  },
  "repositoryId": "01a28437-8d61-7a8c-8915-5bb2074a3d8d",
  "createdUtc": "2026-12-17T13:36:02.913866+00:00",
  "chunkSize": 1048576,
  "hash": "sha256",
  "compression": {
    "codec": "zstd",
    "level": 3
  }
}
```

| Member | Meaning |
|---|---|
| `formatVersion` | 1, 2 or 3 ([Repository formats](#repository-formats)) |
| `packs.targetSize` | Bytes at which a pack is sealed (formats 2 and 3). The console offers 16–512 MiB; the format allows up to 1 GiB, and at least four chunks per pack. Default 64 MiB. |
| `features` | Format 3: `encryption-v1`, `object-lock-v1`. A reader refuses features it does not know. |
| `encryption` | With `encryption-v1`: how the key is described, without key material ([Encryption](#encryption)) |
| `objectLock` | With `object-lock-v1` (S3 only): `{ "mode": "compliance" \| "governance", "days": 1–3650 }` ([Object Lock](#s3-object-lock)) |
| `repositoryId` | The repository's id. Every manifest and every pack header names it. |
| `createdUtc` | When the repository was created |
| `chunkSize` | Bytes per chunk: 64 KiB to 16 MiB in steps of 64 KiB. Default 1 MiB. One size for the whole repository. |
| `hash` | `sha256`, the only one |
| `compression` | `codec` is `zstd` when `level` > 0, else `none`; `level` 0–19, default 3. Writers use the level; each record's codec byte says how it was stored. |

There is no block size apart from the chunk size: disks, memory images, files and SQL Server backup files are all cut
at the repository's chunk size.

## Chunks

**Cutting.** A disk (or a file, a memory image, a SQL Server backup file) is cut into chunks at fixed offsets: chunk
*i* holds bytes `i × chunkSize` up to `(i + 1) × chunkSize`. Only the last chunk of a stream can be shorter. There is
no content-defined chunking: images of disks keep their data at fixed offsets, and change tracking names changed
regions by offset, so fixed chunks find the same data again and let an incremental backup read only the chunks that
change tracking names.

**Chunk id.** The SHA-256 of the chunk's uncompressed data. In an encrypted repository, packs and the pack index
carry a keyed id instead ([Encryption](#encryption)); disk indexes always hold the plain id.

**Zero chunks.** A chunk of only zeros is never stored. Its id is written as 32 zero bytes (an id no real data has).
Readers return zeros for it; a restore can leave a hole.

## Chunk records (BDCK)

A chunk as stored, in a pack or as a format 1 file:

```text
 0        4     5       6         8              12               16
 ┌────────┬─────┬───────┬─────────┬──────────────┬────────────────┬─────────────────────────────┐
 │ "BDCK" │ 01  │ codec │ flags   │ raw length   │ payload length │ payload (zstd frame or data) │
 └────────┴─────┴───────┴─────────┴──────────────┴────────────────┴─────────────────────────────┘
```

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDCK` |
| 4 | 1 | version, 1 |
| 5 | 1 | codec: 0 = stored as it is, 1 = zstd (one frame) |
| 6 | 2 | flags: 0; bit 0 set only on the outer header of an [encrypted record](#encrypted-chunk-records) |
| 8 | 4 | raw length: the chunk's uncompressed length |
| 12 | 4 | payload length |
| 16 | n | payload |

- zstd is used only when it makes the chunk smaller. In the sample, a 1 MiB chunk of repeated text is stored in 182
  bytes (codec 1); a 1 MiB chunk of random data in 1,048,592 bytes (codec 0: header plus data).
- **Checks on every read:** magic, version, codec, flags; record length = 16 + payload length; decompressed length =
  raw length; **SHA-256 of the data = the chunk id**. There is no separate checksum: the id is the check.
- The record is the unit that travels: copies, proxies and tape take it unchanged (from an encrypted repository,
  opened first).

## Pack files (BDPK)

A pack holds many chunk records and ends with a list of them, so that the index can always be rebuilt from the packs.

```text
┌───────────┬─────────┬──────────────────┬─────────┬──────────────────┬─────┬───────────────────────┬───────────┐
│ header 32 │ id 32   │ BDCK record      │ id 32   │ BDCK record      │  …  │ trailer: 44 × records │ footer 64 │
└───────────┴─────────┴──────────────────┴─────────┴──────────────────┴─────┴───────────────────────┴───────────┘
            └────────── record 1 ──────────┘└────────── record 2 ──────────┘
            offset 32 ▲          ▲ offset 64: where the trailer and the index point
```

**Header** (32 bytes):

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDPK` |
| 4 | 1 | version, 1 |
| 5 | 1 | flags, 0 |
| 6 | 2 | reserved, 0 |
| 8 | 16 | repository id |
| 24 | 8 | reserved, 0 |

**Records** follow from offset 32 without gaps: the chunk id (32 bytes; the keyed id in an encrypted repository), then
its record. The id before each record lets a salvage scan read a pack whose trailer is damaged.

**Trailer**, one 44-byte entry per record, in the order the records were written:

| Offset | Size | Field |
|---|---|---|
| 0 | 32 | chunk id |
| 32 | 4 | offset of the record's `BDCK` header in the pack (after its id) |
| 36 | 4 | stored length (16 + payload length) |
| 40 | 4 | raw length |

**Footer** (64 bytes, the last bytes of the file):

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDPF` |
| 4 | 1 | version, 1 |
| 5 | 3 | reserved, 0 |
| 8 | 4 | number of records |
| 12 | 8 | offset of the trailer |
| 20 | 8 | length of the trailer (44 × records) |
| 28 | 32 | SHA-256 of the trailer |
| 60 | 4 | reserved, 0 |

A reader checks: file ≥ 96 bytes; footer magic and version; trailer length = 44 × records; trailer offset ≥ 32;
trailer offset + trailer length + 64 = file length; the trailer's SHA-256; every entry inside the records area.

The sample's Monday pack (2,097,900 bytes) holds four records: chunk 0 (repeated text, 182 bytes, codec 1) at offset
64, chunks 1 and 2 (random, 1,048,592 bytes each, codec 0) at 278 and 1,048,902, and the half chunk 4 (134 bytes,
codec 1) at 2,097,526. Chunk 3, all zeros, is in no pack.

**Size.** A writer hands a pack over for sealing before the next record would make it larger than the target size
(header, records, trailer and footer counted). Offsets are 32-bit, so no pack exceeds 1 GiB.

**Writing and sealing.**

1. A new pack is created as `incoming/<id>.pack` with its header. Records are appended; nothing is synced yet.
2. Sealing writes the trailer and the footer, syncs the file to disk, closes it and renames it to `packs/<hh>/<id>.pack`
   (on Windows with write-through), then syncs the directory.
3. A pack is sealed when it is full, and at every commit for the packs the restore point uses
   ([Committing](#committing)).

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Open: created in incoming/
    Open --> Sealed: trailer + footer, sync, rename into packs/
    Sealed --> Retiring: garbage collection repacks or drops it
    Retiring --> Dead: deleted once the index no longer needs it
    Open --> Dead: empty at flush, or sealing failed
    Dead --> [*]
```

New chunks can be deduplicated against chunks in open and sealed packs. A writer that reuses a chunk in another
writer's open pack has that pack sealed before its own commit.

## The pack index (BDPI)

The index says where each chunk is: pack, offset and lengths. It is a cache of the packs' trailers: delete `index/` and
the repository rebuilds it from the packs when it opens.

**Segments.** `index/` holds one **base** segment (`B-…`) and the **delta** segments written after it (`D-…` with a
higher number). A delta is written at every commit and after every 64 sealed packs; when there are more than 16 deltas
they are merged into one. Garbage collection ends with a new base. When a repository opens, it uses the newest base and
the deltas after it, deletes older segments, and indexes packs that no segment covers yet. If any segment is damaged,
all segments are deleted and the index is rebuilt from the pack trailers.

A segment, written in one pass:

| Part | Size | Content |
|---|---|---|
| entries | 48 × entries | sorted by chunk id, unique: id (32), pack number in the pack table (4), offset of the record (4), stored length (4), raw length (4) |
| pack table | 16 × packs | the packs' ids (GUIDs) |
| fan-out | 4 × 2^bits | for each bucket, the index of the entry after its last one |
| Bloom filter | 8 × words | base segments only: 64-bit words |
| footer | 96 | below |

| Offset | Size | Footer field |
|---|---|---|
| 0 | 4 | `BDPI` |
| 4 | 1 | version, 1 |
| 5 | 1 | kind: 0 = delta, 1 = base |
| 6 | 1 | fan-out bits (0–24) |
| 7 | 1 | Bloom hashes (7 in a base, 0 in a delta) |
| 8 | 8 | sequence number |
| 16 | 8 | entries |
| 24 | 4 | packs |
| 28 | 4 | Bloom words |
| 32 | 32 | SHA-256 of the entries |
| 64 | 32 | SHA-256 of the pack table, fan-out, Bloom filter and footer bytes 0–63 |

- **Fan-out:** a chunk's bucket is the top *bits* bits of its id's first 8 bytes. *bits* is 0 for up to 32 entries,
  otherwise the number of binary digits of (entries − 1) ÷ 32 (integer division), at most 24: about 32 entries per
  bucket. A lookup reads only its bucket's entries and searches them.
- **Bloom filter** (base only): 10 bits per entry (at least 64), 7 hashes. Bit *i* of a chunk is
  (h1 + i × h2) mod m, with h1 = id bytes 8–15 and h2 = id bytes 16–23 with the lowest bit set, as unsigned 64-bit
  numbers that wrap; bit *b* is `1 << (b % 64)` of word `b / 64`.
- **Lookup order:** chunks in open packs and packs not yet in a segment (in memory), then the deltas, newest first, then
  the base: Bloom filter, then the bucket read from the file. A chunk in a pack that is gone or dead counts as missing.

**Memory.** The base stays on disk except its fan-out and Bloom filter: about 1.5 bytes per chunk plus 24 bytes per
pack (20 million chunks, about 20 TB at 1 MiB chunks: about 30 MiB). Deltas are kept in memory at about 48 bytes per
entry until the next garbage collection merges them into a base; after a rebuild from the packs, the whole index is
such a delta until then.

## Format 1: one file per chunk

Each chunk is a file `chunks/<first 4 hex digits>/<64 hex digits of the id>` holding exactly its `BDCK` record, the same
bytes a pack would hold. A chunk is written to `tmp/` and renamed into place unless the file exists already (then it is
deduplicated). Format 1 has no index: the file name is the index. A repository converted to format 2 keeps reading
chunk files that are not packed yet; packing copies each record unchanged into a pack and deletes the file once the
pack is sealed.

## Restore points

A restore point is a directory under `restore-points/` with these files:

| File | Content | Format |
|---|---|---|
| `manifest.json` | What the restore point is and which files belong to it; the commit point | JSON, below |
| `disk-<key>.idx` | Chunk ids of one disk; `<key>` is the disk key with characters other than `A–Z a–z 0–9 - .` as `_` (`scsi0:0` → `disk-scsi0_0.idx`) | [Disk index](#disk-indexes-bdix), zstd |
| `disk-memory.idx` | The memory image of a snapshot with memory (disk key `memory`) | Disk index, zstd |
| `tree-<key>.idx` | The root of a file tree | [File trees](#file-trees-bdtl), zstd |
| `vm-metadata.zst` | The VM's configuration, in the format its platform uses | blob |
| `vm-metadata-memory.zst` | The configuration that goes with the memory image | blob |
| `guest-metadata.zst` | Facts from the guest: volumes, VSS writers, SQL Server databases (`backdafuckup-guest-v2`) | blob |
| `sql-snapshot.zst` | The SQL Server snapshot metadata (`backdafuckup-sql-snapshot-v1`) | blob |
| `vss-documents.zst` | VSS writer and backup component documents (`backdafuckup-vss-v1`) | blob |

A **blob** is the whole file as one zstd frame (level 3); the manifest names its file, the SHA-256 and the length of
its uncompressed content, and its `format`. The VM configuration depends on the platform:

| Platform | `format` of `vm-metadata` | Content |
|---|---|---|
| XCP-ng / XenServer | `xapi-export-metadata` | XAPI's export of the VM's metadata |
| vSphere | `vsphere-config-v1` | JSON: the VM's configuration, with firmware state (`.nvram`, vTPM) when it has one |
| Hyper-V | `hyperv-vm-v1` | JSON: the VM's configuration, with the `.vmgs` file (UEFI variables, vTPM) |
| Computers (agent) | `machine-v1` | JSON: the computer's description |
| Kubernetes | `k8s-resources-jsonl-v1` | The namespace's objects, one JSON object per line |

### manifest.json

The sample's Tuesday restore point (shortened):

```json
{
  "formatVersion": 1,
  "restorePointId": "01a27752-1dc0-7d31-abc7-5c379cf4b67f",
  "repositoryId": "01a28437-8d61-7a8c-8915-5bb2074a3d8d",
  "createdUtc": "2026-12-15T01:30:00+00:00",
  "kind": "Incremental",
  "consistency": "crash",
  "baseRestorePointId": "01a2722b-c1c0-7dfa-b169-80841c9437c8",
  "job": { "id": "0193b6a0-0000-7000-8000-00000000a001", "name": "Nightly servers" },
  "source": { "provider": "VSphere", "platformId": "vcenter-01", "vmId": "vm-1042", "vmName": "app-01",
              "snapshotId": "snapshot-77" },
  "vm": { "vmId": "vm-1042", "name": "app-01", "vCpus": 2, "memoryBytes": 4294967296, "firmware": "efi",
          "secureBoot": false, "hasVtpm": false, "nics": [] },
  "metadata": { "file": "vm-metadata.zst", "sha256": "92661127…c1c624", "length": 49, "format": "vsphere-config-v1" },
  "chunking": { "chunkSize": 1048576, "hash": "sha256", "compression": "zstd" },
  "disks": [
    {
      "key": "scsi0:0", "sourceDiskId": "6000C29d-0000-0000-0000-000000000001", "name": "Hard disk 1",
      "capacityBytes": 4718592, "bootable": true, "storageId": "datastore-11", "storageName": "ds-ssd-01",
      "index": { "file": "disk-scsi0_0.idx", "sha256": "7c9122cf…6efd6a67", "chunkCount": 5 },
      "changeToken": { "kind": "vsphere-cbt", "value": "52 1a 7e 2f 00 00 00 01/11" },
      "stats": { "mode": "Cbt", "readBytes": 1048576, "changedChunks": 1, "newChunks": 1, "zeroChunks": 1, … }
    }
  ],
  "excludedDisks": [],
  "fileTrees": []
}
```

| Member | Meaning |
|---|---|
| `formatVersion` | 1, or 2 when the restore point has file trees. Readers refuse a higher one. |
| `restorePointId`, `repositoryId` | The restore point's id and the repository's (must be this repository's) |
| `createdUtc` | The restore point's time |
| `immutableUntilUtc` | S3 with Object Lock: until when it cannot be deleted |
| `kind` | `Full`, or `Incremental` when every disk was read by change tracking or hash comparison and every file tree has a base. Only a statistic: every restore point is complete. |
| `consistency`, `consistencyReason`, `consistencyWarning` | `crash` or `application`, why, and whether the console warns about it |
| `baseRestorePointId` | The restore point whose disk indexes this one started from. For information only. |
| `job` | The backup job (id and name); left out in a copy |
| `copy` | In a copy: the copy job, the original restore point's id and the original's job ([Copies](#copies-proxies-scale-out-and-tape)) |
| `source` | Platform (`XenServer`, `VSphere`, `HyperV`, `Kubernetes`, `Computers`), platform id, VM id and name, snapshot |
| `vm` | The VM as it was: CPUs, memory, firmware as its platform names it (`bios`, `efi`, `uefi`), Secure Boot, vTPM, network cards, OS name, a summary of the firmware state |
| `metadata`, `memoryMetadata`, `guest`, `sqlSnapshot`, `vssDocuments` | Blobs: `{ file, sha256, length, format }` |
| `chunking` | `{ chunkSize, hash, compression }`; the chunk size must be the repository's |
| `disks` | The disks backed up (below) |
| `excludedDisks` | Disks left out, with the reason: key, source disk id, name, capacity, bootable, storage |
| `memory`, `memoryDiskIds` | The memory image (an entry like a disk's), and which disk of the memory snapshot each disk key is |
| `kubernetes` | A namespace's backup: cluster, namespace, Kubernetes version, objects, volumes (how each was backed up), hooks |
| `fileTrees` | Volumes backed up file by file ([File trees](#file-trees-bdtl)) |
| `domainController`, `adDomain`, `sqlDatabaseCount`, … | Facts the console shows and restores use |
| `arraySnapshot` | Disks read from a storage array's snapshot: array, snapshot names, time, method |

**A disk entry:** `key` (the disk's place: vSphere `scsi0:0`, XCP-ng the VBD's device number, Hyper-V `scsi0:1`,
computers `disk0`, Kubernetes the volume claim's name), `sourceDiskId`, `name`, `capacityBytes`, `bootable`,
`storageId` and `storageName` (datastore, storage repository), `index` (`file`, `sha256` of the uncompressed disk index,
`chunkCount`), `changeToken` (the change tracking position this backup reached: `vsphere-cbt`, `xen-cbt`, `hyperv-rct`),
and `stats`:

| `stats` member | Meaning |
|---|---|
| `mode` | `Full` (read in full), `Cbt` (only changes named by change tracking were read), `HashCompare` (the agent hashed its disk and sent what was new) |
| `fullReason` | Why the disk was read in full |
| `readBytes` | Bytes read from the source |
| `changedChunks` | Chunks read because they changed |
| `newChunks`, `newStoredBytes`, `newDataBytes` | Chunks the repository did not have yet: count, bytes stored (compressed), bytes before compression |
| `zeroChunks`, `unchangedChunks`, `dedupedChunks` | Zero chunks; read but identical to the previous restore point; already in the repository |
| `transport`, `verification`, `durationSeconds` | How the disk was read, a check against a second reading, time taken |

### Disk indexes (BDIX)

The list of chunk ids of one disk, memory image or SQL Server backup file. The whole file is one zstd frame (level 3);
uncompressed:

```text
 0        4     5          8             12                 20                 28
 ┌────────┬─────┬──────────┬─────────────┬──────────────────┬──────────────────┬───────────┬───────────┬─────┐
 │ "BDIX" │ 01  │ reserved │ chunk size  │ disk size        │ entries          │ id of 0   │ id of 1   │  …  │
 └────────┴─────┴──────────┴─────────────┴──────────────────┴──────────────────┴───────────┴───────────┴─────┘
```

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDIX` |
| 4 | 1 | version, 1 |
| 5 | 3 | reserved, 0 |
| 8 | 4 | chunk size |
| 12 | 8 | disk size in bytes |
| 20 | 8 | number of entries = disk size ÷ chunk size, rounded up |
| 28 | 32 × entries | chunk ids in disk order; 32 zero bytes for a zero chunk |

Entry *i* covers bytes `i × chunk size` up to the smaller of `(i + 1) × chunk size` and the disk size. A reader checks
the uncompressed file's SHA-256 against the manifest, the disk size against `capacityBytes`, and the chunk size
against the manifest's.

**Example: reading byte 5,000,000,000 of a disk.** With 1 MiB chunks, it is in entry
5,000,000,000 ÷ 1,048,576 = 4768 (rounded down), at offset 5,000,000,000 − 4768 × 1,048,576 = 471,552 of that chunk.
Take the 32 bytes at 28 + 4768 × 32 of the index: that is the chunk id. Look it up in the pack index, read the record
at its offset, decompress it, and take byte 471,552.

The sample's two disk indexes:

| Entry | Bytes | Monday | Tuesday |
|---|---|---|---|
| 0 | 0 – 1 MiB | `9b5d…` (text) | `9b5d…` |
| 1 | 1 – 2 MiB | `4ffa…` (random) | `4ffa…` |
| 2 | 2 – 3 MiB | `8d6e…` (random) | `6ffa…` (changed: read and stored) |
| 3 | 3 – 4 MiB | `0000…` (zeros) | `0000…` |
| 4 | 4 – 4.5 MiB | `1422…` (half a chunk of text) | `1422…` |

## Incremental backups and deduplication

```mermaid
flowchart TB
    subgraph mon["Monday's disk index (full)"]
        m0["0: A"]
        m1["1: B"]
        m2["2: C"]
        m3["3: zero"]
        m4["4: D"]
    end
    subgraph tue["Tuesday's disk index (incremental)"]
        t0["0: A"]
        t1["1: B"]
        t2["2: C′"]
        t3["3: zero"]
        t4["4: D"]
    end
    subgraph store["Chunks in packs, each stored once"]
        A["A"]
        B["B"]
        C["C<br/>(freed when Monday is deleted)"]
        D["D"]
        C2["C′<br/>(stored on Tuesday)"]
    end
    m0 --> A
    m1 --> B
    m2 --> C
    m4 --> D
    t0 --> A
    t1 --> B
    t2 --> C2
    t4 --> D
```

- **Change tracking** (vSphere CBT, XCP-ng CBT, Hyper-V RCT): the new disk index starts as a copy of the previous
  restore point's; only the chunks the change tracking names are read, hashed and stored. A read chunk whose id equals
  the previous one counts as unchanged.
- **Hash comparison** (computers with the agent): the agent hashes every chunk in use and offers the ids; the server
  asks only for chunks the repository lacks (and a few others, as an audit).
- **Deduplication** covers the whole repository: a chunk any restore point, disk, file tree or SQL Server backup
  already stored is not stored again, whichever VM it came from.
- **No chains.** Tuesday's index names A, B, C′, D itself. Deleting Monday removes only Monday's directory; C is then
  in no index and garbage collection frees it, while A, B and D stay for Tuesday.

## File trees (BDTL)

Some volumes are backed up file by file rather than as a disk image: Kubernetes volumes without CSI snapshots
(`kind` `pvc`, read by a helper pod or the node agent), pod volumes (`pod-volume`), and the folders of computers in
*Folders* mode (`volume`, read by the agent through VSS). The manifest lists each in `fileTrees`:

| Member | Meaning |
|---|---|
| `key`, `name`, `kind`, `reader` | The tree's key (its index is `tree-<key>.idx`), name, what it is, what read it |
| `index` | The root listing's chunk ids, as a disk index whose "disk size" is the listing's length |
| `rootLength` | The root listing's length in bytes |
| `root` | Mode, owner, group and modification time of the root folder |
| `stats` | Files, folders, bytes, problems, files that changed while being read, unchanged files, bytes read, bytes stored |
| `baseRestorePointId` | The restore point whose unchanged files were taken over |
| `changeDetection`, `allReadUtc` | How unchanged files were recognized (`ntfs-record-v1`, `usn-v1`), and when every file was last read |

```mermaid
flowchart LR
    idx["tree-data.idx<br/>(BDIX: chunks of the root listing)"] --> root["root listing (BDTL)"]
    root -->|"directory entry"| sub["listing of a subfolder (BDTL)"]
    root -->|"file entry"| f1["content: chunk ids"]
    sub -->|"file entry"| f2["content: inline (≤ 512 bytes)"]
    sub -->|"file entry"| f3["content: list of ids stored as a stream itself (> 64 chunks)"]
```

Every directory is one **listing**, stored as a stream of chunks. Every file's content is a stream of its own, cut from
the file's first byte at the repository's chunk size. Identical folders give identical listings and deduplicate like
everything else.

**Numbers in listings** are variable-length: `UInt` is unsigned LEB128 (7 bits per byte, low bits first, the high bit
set on all but the last byte, at most 10 bytes); `Int` is a signed number as zig-zag (`(v << 1) ^ (v >> 63)`) in a
`UInt`; `Bytes` is a `UInt` length followed by the bytes.

**A listing:**

| Field | Encoding |
|---|---|
| magic | `BDTL` |
| version | 1 byte: 1, or 2 when an entry carries a stamp |
| entries | `UInt` count, then the entries sorted by their name bytes |

**An entry:**

| Field | Encoding | Meaning |
|---|---|---|
| name | `Bytes` | Not empty, no `/` or NUL, not `.` or `..`, unique in the listing |
| type | 1 byte | 1 folder, 2 file, 3 symbolic link, 4 FIFO, 5 socket, 6 character device, 7 block device |
| flags | `UInt` | 1 changed while read, 2 racy (changed during the read window), 4 unreadable, 8 sparse areas seen, 16 stamped (version 2) |
| mode | `UInt` | Permission bits (`st_mode & 07777`) |
| uid, gid | `Int`, `Int` | Owner and group |
| mtime, ctime | `Int`, `Int` | Nanoseconds since 1970-01-01 UTC |
| inode, links, size | `UInt`, `Int`, `Int` | |
| stamp | 16 bytes | Only with flag 16: the file system's change stamp |
| payload | depends on type | Unreadable: `Bytes` reason. File: content reference. Folder: listing reference, `Int` files below, `Int` bytes below. Symbolic link: `Bytes` target. Device: `Int` device number. |

**A content (or listing) reference:**

| First byte | Then | Use |
|---|---|---|
| 0 inline | `Bytes` data | Files of at most 512 bytes and no chunk |
| 1 direct | `UInt` length, `UInt` n, n × 32-byte chunk ids | Up to 64 chunks |
| 2 indirect | `UInt` length, a reference to the stream of the id list (32 bytes per chunk) | More than 64 chunks; it nests as needed |

Listings below the root are never inline; the root is always direct. Hard links share their content reference. An
incremental backup takes the content reference of a file whose size, times, inode (and stamp) are unchanged from the
previous tree, without reading the file.

## SQL Server backups

The backups of one kind (full, system databases, or logs) the agent takes of a SQL Server instance in one run form one
object under `sql-backups/`: `manifest.json` and one `file-<key>.idx` per backup file, a disk index whose "disk size" is
the file's length. The manifest (`formatVersion` 1):

| Member | Meaning |
|---|---|
| `sqlBackupId`, `repositoryId`, `createdUtc`, `immutableUntilUtc` | As for restore points |
| `kind` | `Full`, `SystemFull` (master, msdb, model) or `Log` |
| `job`, `sessionId`, `source` | The job, the session, the VM or computer |
| `instance`, `productVersion` | The instance (`MSSQLSERVER` for the default instance) and the SQL Server version |
| `chunking` | As for restore points |
| `files` | Per backup file: `key`, `database`, `fileName` (as written on the server, e.g. `shop_20261215T120000Z.trn`), `length`, `sha256` of the whole file, `index`, `backupSet` |

`backupSet` holds what `msdb.dbo.backupset` recorded: the backup set's UUID, type (`D` database, `L` log), first,
last, checkpoint and database backup LSNs, family and database GUIDs, recovery fork GUIDs and fork point, start and end,
copy-only, position, recovery model, sizes, and the database's files. That is everything a point-in-time restore
needs to put fulls and logs in order: the log chain comes from the LSNs and forks, not from links between objects, so
a catalog rebuilt from the repository can still restore to a point in time.

A reader checks each chunk and, at the end, the whole file's length and SHA-256.

## Writing, committing and deleting

### Committing

```mermaid
sequenceDiagram
    participant W as Backup (writer)
    participant P as packs/ and index/
    participant D as Object directory
    W->>P: append chunk records to open packs (incoming/)
    W->>D: disk indexes, tree indexes, blobs (each via tmp/, synced, renamed)
    W->>P: seal the packs it wrote or reuses, then write a delta segment (synced)
    W->>P: sync the file system (syncfs)
    opt S3 repository
        W->>P: upload packs and segment, then the object's files
        W->>D: put manifest.json only if absent
    end
    W->>D: manifest.json via tmp/, synced, renamed (not over an existing one)
    W->>D: sync the object's and the VM's directories
    Note over D: the restore point exists from here on
```

Until the manifest is there, the restore point does not exist, and its chunks are protected only in the memory of the
writing process. If the process ends first, the next opening of the repository removes the directory without a
manifest, and garbage collection removes chunks that nothing refers to.

### Deleting

A restore point or SQL Server backup is deleted by renaming `manifest.json` to `manifest.deleted` (from that moment it
no longer exists; on Windows with write-through), syncing the directory, and deleting the directory. Its chunks stay until a garbage collection finds
them unreferenced.

### Recovery when a repository opens

| Found | What happens |
|---|---|
| files in `tmp/` | deleted |
| an object directory without `manifest.json` (an unfinished write, or `manifest.deleted`) | deleted; an emptied VM directory too |
| a pack in `incoming/` | **salvaged**: its records are read from offset 32 one by one (complete, plausible, and the data matches the id); the good ones get a trailer and footer and the pack moves to `packs/`. A pack without one good record is deleted; one whose header names another repository is left alone and reported. |
| a sealed pack that no index segment covers | its trailer is read and it is indexed |
| a damaged index segment | all segments are deleted and the index is rebuilt from the packs |
| a pack the index names but that is gone | reported: its chunks are missing |
| a pack with a damaged trailer | not used and kept for inspection (no data is deleted for this reason) |

## Garbage collection

Garbage collection removes data that no restore point and no SQL Server backup uses any more.

1. **Mark.** Every committed manifest's disk, memory and SQL file indexes, and every chunk reachable through its file
   trees, are marked (about 11–23 bytes of memory per referenced chunk). Chunks of writes in progress, and of writes
   that commit while the collection runs, count as used.
2. **Safety window.** Nothing written in the 10 minutes before the collection began is deleted or repacked.
3. **Packs.** For each sealed pack, *used* is the bytes of its used records (id, record and trailer entry), *unused*
   the rest:

```mermaid
flowchart TD
    a{"sealed in the last 10 minutes?"} -->|yes| keep["keep"]
    a -->|no| b{"S3: still under Object Lock?"}
    b -->|yes| keep
    b -->|no| c{"any record used?"}
    c -->|no| delete["delete the pack"]
    c -->|yes| d{"S3: younger than the minimum age for repacking?"}
    d -->|yes| keep
    d -->|no| e{"unused ≥ 20 %<br/>(S3: 50 % by default)?"}
    e -->|yes| repack["repack: copy the used records into new packs,<br/>then delete the old pack"]
    e -->|no| f{"smaller than ¼ of the pack size?"}
    f -->|yes| combine["combine with other small packs<br/>(at least two)"]
    f -->|no| keep
```

- Repacking copies records unchanged (no decompression, no decryption). The new packs are sealed and indexed before the
  old ones are deleted. At most 256 GiB of used records are copied per run (S3: 64 GiB), the packs with the most unused
  bytes first; the rest waits for the next run.
- Format 1: chunk files that are unreferenced and older than the window are deleted.
- At the end, a new base index segment replaces the old segments, and `tmp/` files older than an hour are removed.
- The session log and the metric `bdfu_repository_unused_bytes` show what stays unused until a later run.

## Encryption

An encrypted repository (format 3, feature `encryption-v1`) keeps the provider of its storage, or a thief, from reading
its data or its names. It sees only sizes, counts and times.

### Keys

```mermaid
flowchart TD
    pass["passphrase<br/>(or the key file, which holds the KEK)"] -->|"Argon2id: memory, passes, lanes, salt from repo.json"| kek["key-encryption key (KEK), 32 bytes"]
    kek -->|"HMAC-SHA256(KEK, 'bdfu-tape-key-id'), first 8 bytes"| fp["fingerprint XXXX-XXXX-XXXX-XXXX"]
    kek -->|"HKDF-SHA256, salt = repository id,<br/>info 'bdfu-repo-v1'"| rk["repository key"]
    rk -->|"HKDF-Expand 'bdfu-repo-v1 id'"| idk["id key: keyed chunk ids"]
    rk -->|"HKDF-Expand 'bdfu-repo-v1 data'"| dk["data key"]
    rk -->|"HKDF-Expand 'bdfu-repo-v1 file'"| fk["file key"]
    rk -->|"HKDF-Expand 'bdfu-repo-v1 name'"| nk["name key"]
    rk -->|"HKDF-Expand 'bdfu-repo-v1 check'"| ck["check key"]
    dk -->|"HKDF-Expand, info = keyed chunk id"| rec["one key per chunk"]
    fk -->|"HKDF, salt = random 32 bytes,<br/>info 'bdfu-file-v1'"| fil["one key per file"]
```

- Keys are **derived, not stored**. Nothing in the repository wraps a key. The same key list serves tapes and
  repositories (*Settings → Keys*), and the same passphrase gives the same fingerprint for both.
- **`repo.json`** describes the key without key material, so that another installation can add it by its passphrase:

```json
{
  "formatVersion": 3,
  "packs": { "targetSize": 67108864 },
  "features": [ "encryption-v1" ],
  "encryption": {
    "algorithm": "aes-256-gcm",
    "fingerprint": "B20F-20AE-005F-FF7B",
    "kdf": "argon2id",
    "memoryKiB": 65536,
    "iterations": 3,
    "parallelism": 4,
    "salt": "c2FtcGxlLXNhbHQtMTZi",
    "check": "ascPfAqKmTCFdy4BJ8KiDw=="
  },
  "repositoryId": "01a28437-9090-7fa0-a9e8-594bd067ea31",
  …
}
```

  New keys use Argon2id with 256 MiB, 3 passes and 4 lanes (the sample used less). `check` is the first 16 bytes of
  HMAC-SHA256(check key, text), in base64, where the text is

  ```text
  bdfu-repo-check-v1|<repository id, 32 hex>|<formatVersion>|<chunkSize>|<hash>|<features, comma-separated>|
  <algorithm>|<fingerprint>|<kdf>|<memoryKiB>|<iterations>|<parallelism>|<salt>
  ```

  (one line). A wrong key, or a changed description, is refused when the repository opens. The pack size, the
  compression, the creation time and the Object Lock settings are not part of it.

### What is protected

| Item | Protection |
|---|---|
| chunk data | each record sealed with AES-256-GCM ([below](#encrypted-chunk-records)) |
| chunk ids in packs, trailers, the index | keyed: HMAC-SHA256(id key, plain id), so equal data cannot be recognized across repositories. Zero chunks stay zero. |
| manifests, disk and tree indexes, blobs | each file sealed whole (`BDEF`, below) |
| object directory and file names | encrypted or keyed ([Names](#names)) |
| **not protected** | `repo.json`; the pack header (with the repository id), record lengths and the trailer's lengths; index segments (keyed ids, offsets, lengths); the area names `restore-points/` and `sql-backups/`; how many objects and files there are, their sizes and times |

### Encrypted chunk records

The plain `BDCK` record (compressed or not) is encrypted whole and wrapped in an outer `BDCK` header:

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDCK` |
| 4 | 1 | version, 1 |
| 5 | 1 | codec, 0 |
| 6 | 2 | flags, 1 (sealed) |
| 8 | 4 | raw length of the chunk |
| 12 | 4 | payload length = 12 + n + 16 |
| 16 | 12 | nonce (random) |
| 28 | n | AES-256-GCM of the plain record |
| 28 + n | 16 | tag |

The key is the chunk's own key (from the data key and its keyed id); the additional data is the keyed id (32 bytes) and
the outer header (16 bytes). A record costs 44 bytes more than its plain form. Compression comes before encryption.

### Encrypted files (BDEF)

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `BDEF` |
| 4 | 1 | version, 1 |
| 5 | 3 | reserved, 0 |
| 8 | 32 | salt (random): the file's key is HKDF of the file key with it |
| 40 | 12 | nonce (random) |
| 52 | n | AES-256-GCM of the file as an unencrypted repository holds it |
| 52 + n | 16 | tag |

The additional data is the 52-byte header and the text `<area>/<object id>/<plain file name>`, so a file cannot be
moved to another object or name unnoticed.

### Names

- An object directory is `<area>/<n[0..2]>/<n>/`, where `n` is the object id (16 bytes) encrypted with AES-256 in a
  single block under the name key, as 32 hex digits. The VM's id and the time do not appear.
- Every file except `manifest.json` (and `manifest.deleted`) is named by the first 16 bytes of
  HMAC-SHA256(name key, object id ‖ plain name), as 32 hex digits.

The sample's encrypted repository:

```text
restore-points/7a/7a3df7a5dd8c6a24b29a745f922fe46f/
├── 55f356d1ca2dc2f4bf5ae2d0cf91dd4d     disk-scsi0_0.idx   (BDEF)
├── cf54d0088c93251b445c99402282d86d     vm-metadata.zst    (BDEF)
└── manifest.json                        (BDEF)
```

**Data that leaves the repository is plain.** Copies, proxies and tape take records with their plain ids and files
opened, under their plain names; the target protects them by its own means (an encrypted target repository, an
encrypted tape pool). A tape run from an encrypted repository to an unencrypted pool logs a warning.

## S3 repositories

An S3 repository keeps the same files as objects below its folder in the bucket (`s3://<bucket>/<folder>/`). The server
(or the proxy that holds it) works on a local cache with the layout of a directory repository; the bucket is the truth,
and everything in the cache can be rebuilt from it.

| Key | Content | Written |
|---|---|---|
| `repo.json` | As in a directory | Once, only if absent |
| `owner.json` | The lease (below) | When the repository opens, then every minute; deleted when it closes |
| `packs/<hh>/<id>.pack` | Sealed packs, as in a directory | Uploaded when sealed (in parts of 64 MiB above 256 MiB); the local copy is then deleted |
| `index/B-<seq>.bdpi`, `index/D-<seq>.bdpi` | Index segments, as in a directory | After each delta or merge; downloaded only into an empty cache |
| `index/retention` | Object Lock ledger (below) | With Object Lock |
| `restore-points/<vm>/<time>_<id>/<file>` | An object's files | Before its manifest |
| `restore-points/<vm>/<time>_<id>/manifest.json` | The commit | Last, only if absent (`If-None-Match: *`) |
| `sql-backups/…` | The same for SQL Server backups | |

`incoming/`, `tmp/` and `.owner.lock` stay in the cache; format 1 is not possible on S3.

**Order rules.** A pack is uploaded before an index segment or a manifest names it. An object's files are uploaded
before its manifest. A delete removes the manifest first, then the other files. Every upload carries Content-MD5.

**The lease** (`owner.json`): `{"OwnerId": "…", "OwnerName": "backup server …", "HeartbeatUtc": "…"}`, renewed every
minute. Another installation refuses to open the repository while the heartbeat is less than 10 minutes old (unless it
takes the repository over); after writing its own lease it reads it back, so that two installations starting at once
see each other. An encrypted repository's lease names "an installation of backdafuckup" instead of the server.

**Reads.** Chunks are read with ranged GETs; a restore reads runs of up to 16 MiB of a pack per request, bridging gaps
of up to 1 MiB. A quick verify checks each pack's size with a HEAD.

**Leftovers.** An object without a manifest (an interrupted backup or delete) is deleted when the repository opens and
by garbage collection once it is older than the safety window; with Object Lock it is kept (a missing manifest may be
an attack) until its lock has ended and no version of its manifest is left. Multipart uploads older than a day are
aborted by garbage collection, if the key may list them.

**Repacking** reads the trailer of a pack with two ranged GETs (footer, then trailer) and each used record with one,
never the whole pack. *Minimum age for repacking* (the provider's minimum storage time) and *Unused share for
repacking* (default 50 %) are set per repository.

### S3 Object Lock

With `object-lock-v1`, restore points and SQL Server backups cannot be deleted or changed for `days` days, by anyone
(`compliance`) or by anyone without the right to bypass governance (`governance`). The bucket must have versioning and
Object Lock enabled and no default retention.

| Object | Locked until |
|---|---|
| an object's files and manifest | the commit time + `days`; the manifest records it as `immutableUntilUtc` |
| a pack | when uploaded: now + `days` + 7 days. At each commit, the packs the new object uses that are locked for less than its `immutableUntilUtc` are extended to now + `days` + 7 days (so a pack is extended about once a week). |
| `repo.json` | at creation: + `days` + 7 days; extended like the packs |
| `owner.json`, index segments, `index/retention` | never locked: all can be rebuilt |

- **`index/retention`** records the version id the repository wrote of each pack and of `repo.json`, and until when it
  is locked: `{"Versions": {"packs/8a/8a37….pack": {"VersionId": "…", "Until": "2027-01-21T…"}, …}}`. Missing or
  damaged, it is rebuilt from the bucket's versions.
- **Deletes** are refused while an object is immutable. Afterwards every version is deleted by id, the manifest's
  first. A pack is deleted (its version) only after its lock ended (with 5 minutes' margin for clock skew).
- **Deleted from outside:** a delete without version id only adds a delete marker. The repository notices
  (`repo.json` hidden, manifests missing) and can be rolled back to a point in time: newer versions are removed or
  covered by the older version again; index segments are rebuilt from the packs.

## Copies, proxies, scale-out and tape

- **Copies** (copy jobs, moves between extents, imports): the target receives the object's files in plain form
  (manifest first) and only the chunk records it lacks; it checks every record's data against its id, writes the files
  byte for byte, and commits the manifest under its own id, with its own repository id. A copy job's copy has no
  `job`, no `baseRestorePointId` and no change tokens, and has
  `copy: { copyJobId, copyJobName, sourceRestorePointId, sourceJob }`, which leads back to the original. The target
  checks the copy (quick verify) before it counts. Source and target must have the same chunk size.
- **Repositories on backup proxies** have exactly this format on the proxy's disk. The server reaches them over the
  proxy's repository connection.
- **Scale-out repositories:** every extent is a complete repository of its own in this format. Which restore points
  belong to which scale-out repository is kept in the server's catalog.
- **Tape:** `CHNK` records carry chunk records, and restore-point files carry the object's files (plain), in the
  [tape format](tape-format.md).

## Reading a repository without backdafuckup

This Python script restores one disk of a restore point from an unencrypted repository on a disk (format 1 or 2), or
from a bucket copied to a disk. It reads the pack trailers instead of the index, so it needs nothing but the packs, the
restore point's directory and `pip install zstandard`.

```python
#!/usr/bin/env python3
"""Restores one disk of a restore point from an unencrypted backdafuckup repository (format 1 or 2).

Usage: restore-disk.py <repository> <restore point id> <disk key> <image file>
Needs: pip install zstandard
"""
import hashlib, json, pathlib, struct, sys, uuid
import zstandard

repo, point, key, image = pathlib.Path(sys.argv[1]), uuid.UUID(sys.argv[2]), sys.argv[3], sys.argv[4]
if json.loads((repo / "repo.json").read_text())["formatVersion"] not in (1, 2):
    sys.exit("This example reads formats 1 and 2 (format 3 has features such as encryption).")
zstd = zstandard.ZstdDecompressor()

# 1. Where each chunk is: the trailer at the end of every pack lists its records.
where = {}
for pack in (repo / "packs").glob("*/*.pack") if (repo / "packs").exists() else []:
    with pack.open("rb") as f:
        f.seek(-64, 2)
        magic, version, count, offset, length, digest = struct.unpack(">4sB3xIqq32s4x", f.read(64))
        assert magic == b"BDPF" and version == 1, pack
        f.seek(offset)
        trailer = f.read(length)
        assert hashlib.sha256(trailer).digest() == digest, pack
    for i in range(count):
        chunk_id, at, stored, raw = struct.unpack_from(">32sIII", trailer, i * 44)
        where[chunk_id] = (pack, at, stored)

def chunk(chunk_id):
    """A chunk's data: its BDCK record from a pack (or, format 1, its own file), decompressed and checked."""
    if chunk_id in where:
        pack, at, stored = where[chunk_id]
        with pack.open("rb") as f:
            f.seek(at)
            record = f.read(stored)
    else:
        record = (repo / "chunks" / chunk_id.hex()[:4] / chunk_id.hex()).read_bytes()
    magic, version, codec, flags, raw, payload = struct.unpack_from(">4sBBHII", record)
    assert magic == b"BDCK" and version == 1 and flags == 0 and len(record) == 16 + payload
    data = zstd.decompress(record[16:], max_output_size=raw) if codec == 1 else record[16:]
    assert len(data) == raw and hashlib.sha256(data).digest() == chunk_id, "damaged chunk"
    return data

# 2. The restore point: its manifest names the disk's index file.
folder = next(repo.glob(f"restore-points/*/*_{point.hex}"))
manifest = json.loads((folder / "manifest.json").read_text())
disk = next(d for d in manifest["disks"] + [manifest.get("memory") or {}] if d.get("key") == key)
index = zstd.decompress((folder / disk["index"]["file"]).read_bytes(), max_output_size=28 + 32 * disk["index"]["chunkCount"])
assert hashlib.sha256(index).hexdigest() == disk["index"]["sha256"]
magic, version, chunk_size, size, count = struct.unpack_from(">4sB3xIQQ", index)
assert magic == b"BDIX" and version == 1 and len(index) == 28 + 32 * count

# 3. The disk: chunk i holds bytes i * chunk size onward; an all-zero id is a zero chunk (left as a hole).
with open(image, "wb") as out:
    for i in range(count):
        chunk_id = index[28 + 32 * i:60 + 32 * i]
        if chunk_id == bytes(32):
            out.seek(min(chunk_size, size - i * chunk_size), 1)
        else:
            out.write(chunk(chunk_id))
    out.truncate(size)
print(f"{manifest['vm']['name']} {key}: {size} bytes, {count} chunks -> {image}")
```

Run against the sample, it writes both disks; they differ from byte 2,097,152 on (chunk 2), and the zero chunk stays a
hole in the image file:

```console
$ python3 restore-disk.py /srv/backup/repo1 01a277521dc07d31abc75c379cf4b67f scsi0:0 app-01.img
app-01 scsi0:0: 4718592 bytes, 5 chunks -> app-01.img
```

For an encrypted repository, a reader also needs the keys ([Encryption](#encryption)); the server itself, or another
installation with the key, reads it.

## Versions, limits and constants

| Structure | Magic | Version | Where |
|---|---|---|---|
| repository | `repo.json` | `formatVersion` 1, 2, 3 | [repo.json](#repojson) |
| chunk record | `BDCK` | 1 | [Chunk records](#chunk-records-bdck) |
| pack | `BDPK` / `BDPF` | 1 | [Pack files](#pack-files-bdpk) |
| index segment | `BDPI` | 1 | [The pack index](#the-pack-index-bdpi) |
| disk index | `BDIX` | 1 | [Disk indexes](#disk-indexes-bdix) |
| file tree listing | `BDTL` | 1, 2 (stamps) | [File trees](#file-trees-bdtl) |
| encrypted file | `BDEF` | 1 | [Encrypted files](#encrypted-files-bdef) |
| restore point manifest | `manifest.json` | `formatVersion` 1, 2 (file trees) | [manifest.json](#manifestjson) |
| SQL Server backup manifest | `manifest.json` | `formatVersion` 1 | [SQL Server backups](#sql-server-backups) |

| Constant | Value |
|---|---|
| chunk size | 64 KiB – 16 MiB in steps of 64 KiB; default 1 MiB |
| compression | zstd level 0–19 for chunks (0: none), default 3; indexes and blobs always level 3 |
| pack size | console 16–512 MiB, format up to 1 GiB and at least 4 chunks; default 64 MiB |
| chunk id | 32 bytes (SHA-256) |
| headers | `BDCK` 16, pack header 32, record id 32, trailer entry 44, pack footer 64, `BDIX` 28 + 32 per entry, index entry 48, index footer 96 |
| file tree | inline up to 512 bytes; up to 64 chunk ids directly; stamps 16 bytes |
| index | a delta per commit and per 64 sealed packs; merged above 16 deltas; Bloom filter 10 bits and 7 hashes per entry |
| garbage collection | safety window 10 minutes; repack at 20 % unused (S3: 50 %); at most 256 GiB per run (S3: 64 GiB) |
| encryption | AES-256-GCM, 12-byte nonces, 16-byte tags; +44 bytes per record; `BDEF` header 52 bytes + 16-byte tag |
| S3 | lease 10 minutes, renewed every minute; multipart above 256 MiB in 64 MiB parts; uploads older than a day aborted; Object Lock grace for packs 7 days |
