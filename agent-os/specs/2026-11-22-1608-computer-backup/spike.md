# Computer Backup — Spikes

## S2: shadow copies with the Microsoft software provider, read from the shadow devices (2026-11-22, passed)

**Setup.** `bdfu-vss.dll` got three exports (`bdfu_vss_snapshot_create`, `_finish`, `_abort`): `VSS_CTX_BACKUP`, `SetBackupState(select components, bootable system state, copy-only)`, writer metadata as in the VM path, `AddToSnapshotSet` with the Microsoft software provider per volume, `DoSnapshotSet`, `GetSnapshotProperties` (shadow device), then `BackupComplete` or abort and `DeleteSnapshots`. A throw-away harness (not committed) called them, read every shadow device unbuffered in aligned 4 MiB requests, skipped 4 MiB windows without a used cluster (`FSCTL_GET_VOLUME_BITMAP` on the shadow device), hashed and compressed each 1 MiB chunk, then read the same amount from the live volume. Two Windows Server 2025 test VMs on XCP-ng (2 vCPU, Xeon Gold 6248, PV storage):
- a BIOS/MBR server with SQL Server Express: system-reserved partition and C: on an MBR disk, D: and L: on GPT disks with an MSR partition each, a 10 MB FAT config drive;
- a UEFI/GPT domain controller: ESP (FAT32, 260 MB), MSR, C: (with `Recovery\WindowsRE`), the FAT config drive.

**Results.**
- `bdfu_vss_snapshot_create` took 10–12 s, with all writers (Task Scheduler, VSS Metadata Store, Performance Counters, System, ASR, Shadow Copy Optimization, Registry, COM+ REGDB, WMI; also SqlServerWriter, or NTDS and DFS Replication on the domain controller). After `BackupComplete` every writer was `Stable` without failure. No shadow copy was left afterwards (`Win32_ShadowCopy` count 0) in 15 runs.
- **Every volume was snapshotted, including FAT and the ESP (FAT32).** No volume was skipped. The ESP therefore does not need the live read path on Windows Server 2025; the live path stays as the fallback for volumes the provider refuses.
- `FSCTL_GET_VOLUME_BITMAP` works on the shadow devices, also on FAT32 (the ESP: 34 of 260 MiB in use). `FSCTL_GET_NTFS_VOLUME_DATA` fails on FAT (expected); the cluster size must come from the file system there (the harness assumed 4096 and got "more data available" on the 10 MB FAT volume with smaller clusters).
- Read speed from the shadow devices (unbuffered, 4 MiB, 1 reader): 580–1015 MB/s; the live volume afterwards 840–1130 MB/s. Per volume 59–99 % of the live speed, the large volumes 71–99 %. The live reads came second and may have profited from storage caches; either way the reads are far faster than the hashing.
- Not tested here (no such volumes in the lab): BitLocker, ReFS, shadow storage overflow. They go into the lab runbook (section C).
- **The VM freeze path is unchanged** after moving its completion code into shared helpers: prepare, freeze (frozen after 0.8 s), thaw with `BackupComplete`, all writers `Stable`. The two modes exclude each other: a computer snapshot while a VM backup is prepared is refused (`VSS_E_SNAPSHOT_SET_IN_PROGRESS`, "A VM backup of this agent is preparing or holding a freeze"), and a VM prepare while a computer backup holds shadow copies too ("A computer backup of this agent holds shadow copies"). Note for callers: `bdfu_vss_freeze` writes no message on success, so the out pointer must start as null.

## S3: agent CPU for SHA-256 and zstd (2026-11-22, passed with a design consequence)

Same harness, single thread, 1 MiB chunks, zstd level 3, on the same 2-vCPU VMs (Cascade Lake, no SHA instructions):

| Runtime | SHA-256 | zstd on system data (ratio 1.37) | zstd on sparse data (ratio 30–90) |
|---|---|---|---|
| .NET Framework 4.8 (`SHA256Cng`) | 345–357 MB/s | 148 MB/s | 620–1120 MB/s |
| .NET 10 (`SHA256.HashData`), background priority | 326–391 MB/s | 196–225 MB/s | 890–1930 MB/s |

- Hashing every used byte costs about one core per 350 MB/s. An incremental run of a disk with 37 GiB in use costs about 110 s of one core for hashing; compression only runs for the chunks the server asks for (new data).
- A full run compresses everything: about 170–250 s of one core per 37 GiB of system data.
- **Consequence:** hash and compress on 2 worker threads beside the reader (bounded by the job's priority setting). Read speed is not the limit; the CPU is.
- Background priority (`THREAD_MODE_BACKGROUND_BEGIN`) did not slow the run on an idle VM (as expected); its effect under load is a lab runbook item.

## S5: SYSTEM hive (2026-11-22, mechanics passed; boot pending S4)

- **Clean in the snapshot:** 13 of 13 snapshots had a clean SYSTEM hive (base block sequence numbers equal), 6 without and 5 with `RegFlushKey` before the snapshot, plus the two long runs. The Registry writer flushes the hives during the freeze. `RegFlushKey` stays as cheap insurance.
- **Patch in place with DiscUtils.Registry** on a real Windows Server 2025 SYSTEM hive (17.5 MiB, opened from a fixed-length buffer, so growing would have failed): `Start` set and `StartOverride` removed for `pciide`, `intelide`, `atapi`, `storahci`, `LSI_SAS`, `stornvme`. The hive length stayed the same, 622 bytes changed, the base block checksum stayed valid, the sequence numbers stayed equal, and reopening showed the new values.
- **Finding:** on this Windows Server 2025 VM `pciide`, `storahci`, `LSI_SAS` and `stornvme` already have `Start = 0` but are disabled by `StartOverride` (`0 = 3`, `1 = 3`). Setting `Start` alone would not help; removing `StartOverride` is the part that matters.
- Pending: a patched image boots on the other platform (with S4, or in phase 1b when the restore path exists).

## Open spikes

- **S4** P2V boot of real hardware (needs a test PC and a physical server).
- **S8** XCP-ng NFS SR over our NFS server with fixed-VHD files.
- **S1, S6, S7** for bare metal (WinRE, our ISO, DISM API).
