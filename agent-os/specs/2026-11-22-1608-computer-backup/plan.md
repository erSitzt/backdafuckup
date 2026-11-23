# Computer Backup — Plan

## Context

The server protects VMs (XCP-ng, vSphere) and Kubernetes. Physical computers — Windows workstations and servers, later Linux and macOS — need the same protection, in the same repositories, with the same restore paths, managed centrally. Decisions and scope: `shape.md`.

## What the code allows (verified 2026-11-22)

- **Computers fit as one more provider.** Jobs, schedules, sessions, retries, scale-out placement, retention, restore point rows and metrics all hang off `BackupJob.ConnectionId` → `IHypervisorProvider`. `VmBackupTask` already handles per-disk images through `DiskBackupPipeline`, file trees through `IVmBackupSession.FileTrees` + `FileTreeBuilder`, and consistency through `IVmBackupSession.GuestFreeze`.
- **The repository has a GC-safe existence check.** `ChunkWriterBase.TryReuseChunk(id)` (`Storage/LocalDirectoryRepository.Io.cs`) finds a chunk and protects it for the writer's commit; `StoreEncodedChunkAsync` decodes a `BDCK` record, checks its SHA-256 and stores it as it is. Both are reachable only through `IRestorePointImport` today; `IRepositoryWriter` has one implementation, so exposing them is cheap.
- **A failed attempt is not wasted.** Disposing a writer without commit flushes its packs; chunks uploaded by a failed attempt stay findable by `TryReuseChunk` until GC runs, so a retry re-reads but does not re-send.
- **`ZstdSharp.Port` targets netstandard2.0**, so the agent can compress into the repository's `BDCK` format itself.
- **One backup session at a time by default** (`EngineOptions.MaxConcurrentBackupSessions = 1`; maintenance waits for backup sessions). Sessions must never wait hours for computers that are off: see Scheduling.
- **`ScheduleCalculator.Previous`** exists, so a missed run is computed without a new table.
- **Push install by host name is close:** `AgentDeployer.Deploy(addresses, user, password, …)` takes addresses; only the address lookup through the hypervisor needs a way around.
- **vSphere metadata is read in 4 places** (`VSphereRestoreSession` ×2, `VSphereInstantRecovery` ×2); `VSphereConfig` is a plain record, so a computer's configuration can be generated into it.
- **XCP-ng restores always use `import_metadata`**; a VM built from a description needs its own branch. No SR or VM creation code exists in `Backdafuckup.Xen` yet.
- **File-level restore needs only raw disk images** (`GuestImage` on `manifest.Disks`), so it works on computer restore points unchanged.

## 1. Data model

| Topic | Design |
|---|---|
| Job objects | New `HypervisorKind.Computers` with one built-in connection "Computers", created at startup by `ComputerConnection.EnsureAsync` (with a placeholder credential, since `CredentialId` is required and secrets are protected at run time). The Infrastructure page does not offer this kind. Rejected: a nullable `ConnectionId` (about 15 files use `job.Connection.*`) and a separate job kind (would duplicate scheduler, retention and UI). |
| Computer | New table `computers` (`ComputerEntity`): `Id`, `NativeId = "computer-{Id:N}"`, `Name`, `AgentId?`, `MachineGuid`, `SmbiosUuid`, `BiosSerial`, `Manufacturer`, `Model`, `ProductType` (workstation/server), `LastDescriptor` (jsonb summary), `DeletedUtc`. `AgentEntity` gets `ComputerId?`. |
| Binding | In `AgentService` enroll/update: an agent that matched no known VM is bound to its computer by `MachineGuid` (`HKLM\SOFTWARE\Microsoft\Cryptography`, new `AgentHostInfo.MachineGuid`), else SMBIOS UUID + host name, else a new computer "discovered". A re-installed agent keeps its computer, so native id and chains survive. **Any agent can be added as a computer by hand**, also one in a VM (tests; VMs on hypervisors we do not support). |
| Finding the agent | `AgentService.FindForObjectAsync(nativeId)`: `computer-…` through `computers.AgentId`, else `FindForVmAsync`. Replaces the lookups in `FileRestoreSessionRunner`, `FileRestoreEndpoints`, `SqlRestoreRecovery`, `SqlRestoreCleanup`, `SqlPublishSessionRunner`. |
| Object kind | `RestorePointObjectKinds.Computer`, derived in `BackupSessionRunner.ApplyManifest` and `TapeCatalogRebuild` from `manifest.Source.Provider == Computers`; `SessionQueue.EnqueueBackupAsync`, `ObjectKindUi`. |
| Retention | Unchanged: per job and `VmNativeId` = the computer's native id. Disks are matched to the base by `SourceDiskId` = GPT disk GUID, else `mbr-{signature}`, else the device serial (disk numbers change between boots); keys `disk0..n`. |
| Job settings | Owned JSON `BackupJob.Computer` (`ComputerBackupSettings`): `Mode` (EntireComputer \| Volumes \| Folders), `Volumes`, `Folders` {Include, ExcludeMasks}, `ExcludeUsbDisks = true`, `WaitOnlineMinutes = 10`, `CatchUp = UntilNextRun`, `MaxMbps`, `LowPriority` (default on for workstations), `CopyOnly = true`. `MaxParallelVms` is reused as "computers at once" (default 8 for this kind). |

## 2. Image backup

### 2.1 VSS with the Microsoft software provider (`native/bdfu-vss`)
New exports with their own state (the VM-freeze path keeps `g_state`; a mutex refuses both at once):
- `bdfu_vss_snapshot_create(copyOnly, volumesJson, &json)`: `CreateVssBackupComponents` → `InitializeForBackup` → `SetContext(VSS_CTX_BACKUP)` → `SetBackupState(select components, bootable state, VSS_BT_COPY | VSS_BT_FULL)` → `GatherWriterMetadata` (components as in `bdfu_vss_prepare`) → `StartSnapshotSet` → `AddToSnapshotSet(volume, Microsoft software provider)` per volume (unsupported volumes reported, not fatal) → `PrepareForBackup` → `DoSnapshotSet` → `GetSnapshotProperties`. Returns set id, per volume the shadow device (`\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN`), writers, status.
- `bdfu_vss_snapshot_finish(succeeded, &json)`: `SetBackupSucceeded`, `BackupComplete`, `GatherWriterStatus`, `SaveAsXML`, release (deletes the non-persistent snapshots).
- `bdfu_vss_snapshot_abort()`.
Our own provider stays registered; it accepts volumes only while a VM freeze is active, so it never takes part here. Before the snapshot the agent flushes `HKLM\SYSTEM` (`RegFlushKey`), so the hive in the snapshot is clean for the P2V fixup.

### 2.2 One raw image per physical disk (agent)
- **Layout** (`Agent/Machine/WindowsDiskLayout`): `IOCTL_DISK_GET_DRIVE_LAYOUT_EX`, `IOCTL_DISK_GET_LENGTH_INFO`, `IOCTL_STORAGE_QUERY_PROPERTY` (bus type, serial, sector sizes); volume ↔ partition via `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`. Removable and (by option) USB disks are left out; dynamic disks, Storage Spaces and RAW disks are skipped with a warning (phase 1).
- **Read plan** (`Agent.Core/Machine/DiskReadPlan`, pure, unit-tested): ordered regions covering `[0, size)`:
  - `Snapshot(device, offset)`: partitions whose volume was snapshotted (NTFS, ReFS; also the WinRE partition without a letter). BitLocker volumes are read decrypted through the shadow device;
  - `Live(PhysicalDrive, offset)`: partition table, gaps, GPT backup header, MSR, OEM/unknown partitions, locked BitLocker volumes and any volume the provider refuses — small or rarely written; the descriptor records `read: live`. (Spike S2: the Microsoft provider snapshots FAT volumes and the ESP too, so they take the snapshot path.);
  - `Zero`: free clusters (`FSCTL_GET_VOLUME_BITMAP` on the shadow device) and the clusters of `pagefile.sys`, `hiberfil.sys`, `swapfile.sys` and the shadow storage files (`FSCTL_GET_RETRIEVAL_POINTERS` inside the snapshot). A chunk with some used clusters is read with its free parts zero-filled, so free-space garbage causes no changes.
- **Reading** (`WindowsRawReader`): `FILE_FLAG_NO_BUFFERING`, aligned 4 MiB reads, one reader per disk, `THREAD_MODE_BACKGROUND_BEGIN` with `LowPriority`, `SetThreadExecutionState(ES_SYSTEM_REQUIRED)` while running.
- **Chunks** (`ChunkAssembler`): the repository's chunk size at fixed disk offsets, last chunk per `ExtentMath.ChunkLength`; an all-zero chunk is `ChunkId.Zero` as on the server.
- **CPU, not the disk, is the limit** (spike S3: SHA-256 ~350 MB/s and zstd ~150–250 MB/s per core on system data, shadow reads 600–1000 MB/s): hash and compress on 2 worker threads beside the reader; compress only the chunks the server asks for. FAT volumes take their cluster size from the file system (`FSCTL_GET_NTFS_VOLUME_DATA` is NTFS only).
- **Shadow storage overflow:** the snapshot vanishes, reads fail, the attempt fails with "shadow storage too small (vssadmin list shadowstorage)".

### 2.3 Protocol "hash first" (agent pushes, HTTP/1.1)
Command `AgentCommandKinds.MachineBackup` (operation id), capability `machine-backup-v1`, DTOs in `Agent.Protocol/MachineProtocol.cs`, routes under `api/agent/machine-backups/{op}`, each authenticated and bound to the agent.

| Call | Purpose |
|---|---|
| `GET {op}` | Request: mode, chunk size, compression level, disk/volume selection, folders, copy-only, bandwidth, audit count. |
| `POST {op}/snapshot` | Snapshot report: layout and machine facts (descriptor), VSS writers, guest info (as for VMs: SQL, AD facts), warnings. |
| `POST {op}/next` | Long poll: `{disk}` \| `{tree}` \| `wait` \| `done` \| `stop`. Work is handed out as `VmBackupTask` opens each reader (respects `MaxParallelDisks`). |
| `POST {op}/disks/{key}/offers` | Binary batch (16–64 entries): `[u64 chunk][u8 kind][32 B id \| u64 zero-run length]`. Answer: chunk indexes to upload, each `new` or `audit`. |
| `PUT {op}/disks/{key}/chunks` | Binary: `[u64 chunk][32 B id][u32 length][BDCK record]`, 16–32 MiB per request. Wrong hash or format → 422 naming the chunk. |
| `POST {op}/disks/{key}/end` | Counts and the agent's read/hash/compress timings. |
| `POST {op}/progress` | Heartbeat; the answer may say stop. |
| `POST {op}/finish` | VSS `BackupComplete` result, writer states, backup components XML. |

- **Server decision per offered chunk:** zero id → zero; equal to the base index entry → unchanged (base pinned); `writer.TryReuseChunk(id)` → deduplicated; else request it.
- **Uploads:** `writer.PutEncodedChunkAsync` decodes and hash-checks, then stores the agent's record unchanged; compression runs on the computer.
- **Audit:** per disk and run about 8 random chunks that matched base or repository are requested and checked.
- **Coverage:** at `end` every chunk index must be offered or covered by a zero run, and no requested upload outstanding; else the disk fails.
- **Agent memory:** a bounded window (64 MiB) keeps recently read chunks for the answer; an older one is re-read from the same snapshot and its hash checked again.
- **Resume:** idempotent per `(disk, chunk)`, 3 retries with backoff; agent restart (new RunId) or 5 minutes of silence fails the attempt; the job retry re-reads, uploaded chunks are reused.
- **net48:** raise the connection limit per server to at least 4.
- **Metrics:** `ReadBytes` (agent), `UnchangedBytes`, `DedupedBytes`, `NewDataBytes`, `StoredBytes` (≈ network). The agent's timings feed `SourceLoad`; the throughput chart works as for VMs.

### 2.4 Server ingest
The proxy NBD path would move every allocated byte over the network on every run, so it is not used.
- `Core/DataMover/Abstractions.cs`: `IPrehashedDiskSource : IDiskSource { Task RunAsync(IPrehashedDiskSink sink, CancellationToken) }`, `IPrehashedDiskSink` (offer → need list, receive, report timings), `record struct ChunkOffer(long Chunk, ChunkId Id, int ReadBytes)`.
- `DataMover/DiskBackupPipeline.cs`: case `IPrehashedDiskSource` → new `PrehashedIngest.RunAsync(state, baseIndex)` with the same `RunState`, counters and progress, building a complete `ChunkIndex`.
- `IRepositoryWriter`: `bool TryReuseChunk(ChunkId)`, `PutEncodedChunkAsync`.
- `Manifest.cs`: `DiskBackupMode.HashCompare` (only with a base index); `BackupHealth`: reason `hash_compare`.
- `BackupSessionRunner.BackupDiskAsync`: with `HashCompare` load the base index although the read is full, compare index by index (no refusal on a size change); the run is incremental when every disk had a base.

### 2.5 Manifest
- `Source = ManifestSource(Computers, <server platform id>, computer native id, host name, VSS set id)`.
- `Vm` (`VmDescriptor`) from the facts: logical CPUs, memory, firmware `uefi`/`bios`, secure boot, OS name, NICs (`Device "0","1",…`, MAC, adapter name).
- Metadata blob **`machine-v1`**, JSON of `Core/Machines/MachineDescriptor`: hardware (maker, model, serial, SMBIOS UUID, virtual or not), firmware, OS (family, name, version, build, edition, product type, architecture, system root, boot and system volumes), CPU, RAM, disks → partitions (offset, length, type, GUIDs, attributes, name) → volume (GUID path, mount points, file system, label, cluster size, used bytes, BitLocker state, boot/system, `read` = snapshot \| live \| skipped), NICs (MAC, addresses, DHCP, gateways, DNS, driver), boot-critical storage and network drivers (service, INF, hardware ids), WinRE location, VSS result.
- Per disk a blob `alloc-{key}`: the free extents that were zeroed (bare metal skips them).
- `Guest`, `VssDocuments` as for VMs.

## 3. Folder mode
- **Agent:** `Agent.Core/Machine/TreeStreamWriter` (netstandard2.0 port of `MoverTreeWriter`, `BDFUTRE1`), `PreviousTreeReader` (`BDFUPRV1`); `Agent/Machine/FolderTreeWalker` snapshots only the volumes holding the folders and walks the shadow copy with backup semantics (SeBackupPrivilege). mtime = LastWriteTime, ctime = ChangeTime, inode = FileId, links = NumberOfLinks; unchanged files (same size, mtime, ctime, FileId) are sent as unchanged; exclude masks apply.
- **Server:** `ComputerBackupSession.FileTrees` returns one tree per volume (key `C`, name `C:`, kind `volume`, reader `agent-vss`); `OpenFileTreeAsync` streams `PUT {op}/trees/{key}`; `GET {op}/trees/{key}/previous` serves the previous tree.
- **Limits:** changed files are sent whole (chunks still deduplicated); ACLs, alternate data streams and attributes come with a later `BDFUTRE2`.

## 4. Restores

### 4.1 Files
Browsing is unchanged (`GuestImage` on the raw images, drive letters from `MountedDevices`; BitLocker volumes are plain in the backup). The agent target uses `FindForObjectAsync`; `FileRestoreTargetDto.VmNativeId` accepts computer ids.

### 4.2 As a new VM (P2V)
- **Gate:** `RestoreSessionRunner.CheckKindAsync` and `OperationEndpoints` allow `Computers` → XenServer or VSphere, new VM only, `machine-v1` required; the target connection is given explicitly.
- **Request:** `RestoreRequestDto.Machine` (`MachineRestoreDto`) → `VmRestorePlan.Machine`: controller (auto \| lsisas \| sata \| ide \| pvscsi), NIC model (auto \| e1000e \| e1000 \| vmxnet3), CPUs, memory, `ApplyBootFixups = true`, guest tools ISO (XCP-ng); `NetworkMap` keyed `"0","1",…`.
- **vSphere** (`VSphere/VSphereMachineConfig.cs`): `machine-v1` → `VSphereConfig` (guestId from the OS, `efi`/`bios`, secure boot, CPUs, memory) with generated `DevicesXml` (LSI SAS by default, SATA AHCI as option; one `VirtualDisk` per disk with `backing.uuid = SourceDiskId`; `VirtualE1000e` NICs). Used through `VSphereConfigs.Resolve(metadata, manifest, machine)` at the 4 places.
- **XCP-ng** (`Xen/XenMachineVm.cs`, from `XenRestoreSession.CreateVmAsync`/`ValidateAsync` when the format is `machine-v1`): clone a template by OS (fallback "Other install media"), drop `other_config:disks`, set CPUs, memory, `HVM_boot_params:firmware`, `platform:secureboot` (warn without pool certificates), `VBD.create` per disk (boot disk bootable), `VIF.create` per mapped NIC, optional guest tools ISO, then the existing `CompleteAsync`. Validation: disks over 2 TiB do not fit VHD storage; emulated IDE shows at most 3 disks before PV drivers.
- **Boot fixup** (new `src/Backdafuckup.Machines`): `WindowsBootFixup.PlanAsync(reader, manifest, target)` finds the boot volume by the descriptor, opens NTFS read-only (DiscUtils), reads `Windows\System32\config\SYSTEM` and its cluster runs, checks the hive is clean (base block sequence numbers equal; else no patch, a warning), edits it in memory with DiscUtils.Registry keeping its length, and returns byte patches into the same clusters (no NTFS metadata written). In the current control set: `Start=0` for `pciide`, `intelide`, `atapi`, `storahci`, `LSI_SAS`, `stornvme`, their `StartOverride` removed; Windows 7/2008 R2 only: `CriticalDeviceDatabase`; a domain controller gets `NTDS\Parameters\Database restored from backup = 1` (non-authoritative restore). `PatchedDiskImage : IDiskImageSource` lays the patches over `RestorePointDiskImage` for every disk writer.

### 4.3 Instant recovery on vSphere
`InstantRecoveryEndpoints` accept a `Computers` source; `VSphereInstantRecovery.PlanVm`/`CreateVmAsync` use the resolver; `InstantRecoverySessionRunner` writes the fixup patches into the disk's overlay before power-on (new `InstantRecoveryFileSystem.WriteAsync(path, offset, data)`).

### 4.4 Instant recovery on XCP-ng (new; computers and XCP-ng VMs)
- The backup server's NFS server (`InstantRecoveryFileSystem`) serves an NFS SR: directory `<sr-uuid>`, per disk `<vdi-uuid>.vhd` = the restore point image as a dynamic VHD with every block allocated (a fixed VHD fails the storage manager's fast scan), writes into the overlay.
- `SR.introduce` + `PBD.create/plug` + `SR.scan` on the target pool; the VM from the XAPI metadata (XCP-ng VMs) or from `machine-v1` (computers, with the boot fixup); power on.
- Then `VDI.pool_migrate` (live storage migration to a real SR) or discard (VM, PBD and SR removed, our SR only).
- Gated by spike S8 (fixed VHD on NFS SR, tapdisk behaviour, migration).

### 4.5 Bare metal
- **Media**, split so that media can be made for a computer that is already dead:
  1. a base image per Windows build and architecture, built once by any agent (capability `recovery-media-v1`, `Agent/Machine/WindowsRecoveryBaseBuilder`): `winre.wim` (via `reagentc /info`, else `System32\Recovery\Winre.wim`), DISM API mount, our tool and `winpeshl.ini`, unmount with commit; media BCD stores (`bcdedit /createstore`, ramdisk `\sources\boot.wim`); `etfsboot.com`, `efisys.bin`, `boot.sdi`, `bootmgr`, `bootmgfw.efi` from `%windir%\Boot`; uploaded to the server's data folder;
  2. a per-computer layer assembled by the server: storage and network drivers named in the descriptor, taken from the computer's latest restore point (DriverStore, read like FLR), plus `recovery.json` (server URL, certificate pins, computer id);
  3. download as an ISO from our own `RecoveryIsoWriter` (ECMA-119 + Joliet + El Torito with a BIOS entry and a UEFI entry, streamed), or a USB zip (FAT32, UEFI).
- **Restore tool** (`src/Backdafuckup.Recovery`, self-contained .NET, invariant globalization, Agent.Core for pinning and block pulls; native fallback per S1): `wpeinit`, `drvload` of the media's drivers, network (DHCP or static), pairing code approved in the console (a temporary recovery agent tied to the computer, expiring), the operator picks the restore point and maps disks, partitions recreated with the original GUIDs/signatures (a bigger disk grows the last data partition; the recovery partition moves to the end), data pulled in parallel through the publish block protocol plus an allocation map (`GET publishes/{id}/disks/{n}/map`), `FSCTL_EXTEND_VOLUME`, `bcdboot`, `dism /add-driver` for new hardware, SYSTEM boot-start values and the DC flag through `reg load`, reboot.
- **Server:** `SessionKind.BareMetalRestore`, `Computers/BareMetalRestoreRunner` with `DiskPublishes` to the recovery agent.
- **Limits:** same firmware type, same or bigger disks; smaller disks, BIOS↔UEFI and 4Kn↔512e later.

## 5. Scheduling, concurrency, install
- **Missed runs:** the scheduled session waits `WaitOnlineMinutes` for offline computers, outside the `MaxParallelVms` slots (`ComputerPhases : VmPhases` waits for the agent before taking a slot); they end as `Warning` "offline, backs up when online".
- **Catch-up:** `JobScheduler` calls `Computers/ComputerCatchUp.DueAsync(job, now)`: due when no restore point of this job since `ScheduleCalculator.Previous`, `now < Next`, the agent is online, and fewer than `RetryCount + 1` tasks since the due time. All due computers go into one `EnqueueBackupAsync(…, "Catch-up", objects)`.
- **Capacity:** computer sessions get their own bucket in `SessionRunnerService.HasCapacity` (`MaxConcurrentComputerBackupSessions = 2`), so they never block VM jobs or maintenance.
- **Agent:** machine backups run in their own lane (not the single work slot); no self-update is offered while one runs; on pre-shutdown the agent reports "shutting down", the task fails and the computer stays due. Wake-on-LAN through another agent in the subnet is optional later.
- **Push install:** `AgentDeployer.InstallOnHostAsync(host, credentialId, …)` → `Deploy([host], …)`, then waits for an agent with that host name or address to enroll and binds it; `InstallAgentsDto.Hosts`. Docs: `ADMIN$`/SMB through the firewall, `LocalAccountTokenFilterPolicy` for local accounts; the setup package with token for software distribution or group policy.

## 6. Phases and tasks

1. **Save this spec** and the product context (roadmap: next item of phase 2, before users/roles/audit; mission: physical computers).
2. **Spikes** (results in `spike.md`; S2–S5 gate phase 1, S8 gates XCP-ng instant recovery, S1/S6/S7 gate bare metal):
   - **S2** system-provider VSS from the mingw DLL: writers, device paths, ESP/WinRE/ReFS (`FSCTL_GET_VOLUME_BITMAP` there?), BitLocker plain, shadow storage overflow, unbuffered read speed of the shadow device ≥ 80 % of the raw disk (SATA SSD, NVMe, HDD).
   - **S3** agent CPU for SHA-256 + zstd at background priority on an office PC: under 2 cores at disk speed; net48 (CNG) vs net10.
   - **S4** P2V boot: a Win11 (UEFI, NVMe, BitLocker) and a Windows Server (BIOS, RAID controller) → vSphere (LSI SAS, e1000e) and XCP-ng (UEFI/BIOS, emulated IDE, then PV tools): which Start values are needed; activation notes.
   - **S5** offline hive patch in place: how often the snapshot hive is dirty with and without `RegFlushKey`; the patched VM boots.
   - **S8** XCP-ng NFS SR on our NFS server with fixed-VHD files over a restore point: introduce, plug, scan, boot, `VDI.pool_migrate`.
   - **S1** .NET 10 self-contained (or Native AOT) in WinRE of Win10 22H2/Win11 24H2/Server 2019–2025: console, HTTPS with pinning, raw disk writes, `drvload`/`bcdboot`/`dism`/`reg`/`wpeinit`/`netsh` present.
   - **S6** our ISO boots: physical UEFI and BIOS, iLO/iDRAC virtual media, vSphere EFI VM.
   - **S7** DISM API from the agent service (LocalSystem): mount and commit `winre.wim`, time and temp space.
3. **Phase 1a — image backup of Windows computers** (2026-11-22: built and live-tested on a lab VM added as a computer, runbook P1–P4; then the catch-up, the own capacity bucket and push install by host name; deviation: an offline computer waits inside its slot, kept simple for tens of computers): model and migration `AddComputers`, built-in connection, binding, console page *Computers* (list, add, push install, setup package), job editor for computer jobs, `MachineProtocol`, VSS exports, agent `Machine/*`, server `Computers/*` (provider, backup session, hashed disk source, endpoints, catch-up), `PrehashedIngest`, writer additions, object kind wiring, capacity bucket.
4. **Phase 1b — files and restore as VM:** `FindForObjectAsync` call sites, `Backdafuckup.Machines` (boot fixup, patched image), restore gate, `MachineRestoreDto`, vSphere resolver, `XenMachineVm`, restore wizard for computers. vSphere first, then XCP-ng. (2026-11-22: built with fakes for both; deviations: the boot fixup lives in `Backdafuckup.FileLevel/Machines` (DiscUtils NTFS and Registry are there) and `PatchedDiskImage` in `Backdafuckup.DataMover`, no new project; the server turns `machine-v1` into a neutral `Core.Hypervisor.MachineVmSpec` (`VmRestorePlan.Machine`), so the providers need no agent protocol; vSphere builds a `VSphereConfig` from it in the restore session (the resolver for instant recovery comes with 1c); the NICs start without traffic by default, on XCP-ng through VIF locking mode `disabled`. Live boot on both platforms: runbook P10/P11.)
5. **Phase 1c — instant recovery of computers on vSphere.** (2026-11-22: built; `PlanVm`/`InstantRecoveryVmSpec` take the `MachineVmSpec`, the vSphere side builds the config through one helper (`VSphereInstantRecovery.Config`), the runner plans the boot fixup and writes it into the overlay with `InstantRecoveryFileSystem.WriteFile` before the VM starts. Deviation: no hardware choices for an instant recovery yet (the computer's facts, LSI Logic SAS, E1000E), so no new columns.)
6. **Phase 2:** 2a folder mode (2026-11-22: built: `TreeStreamWriter`/`PreviousTree`/`FolderTreeWalker` in Agent.Core, `WindowsFolderSource` with FileIdBothDirectoryInfo and backup semantics, next action `tree` with GET previous / PUT stream / error, trees named by drive letter and shown as `C:\` in the file browser, restore into the computer allowed; deviation: hard links are not detected on Windows (stored per name));  2b instant recovery on XCP-ng (computers and XCP-ng VMs) (2026-11-23: built: `XenInstantRecovery` implements `IInstantRecoveryPlatform`; SR identity derived from the datastore name, `SR.introduce` + one PBD (not shared) + `PBD.plug`, files `<vdi-uuid>.vhd` = the disk as a dynamic VHD (`VhdBaseImage`: footer copy, header, full BAT, per 2 MiB block a 64 KiB lead ending in the bitmap, then the data in place; live S8 on 2026-11-23 showed that the storage manager's fast scan (`vhd-util scan -f`) reads the footer copy at the start, so fixed VHDs fail with SR_BACKEND_FAILURE_40), `sm-hardlink.conf` = 0 so the storage manager renames instead of linking; `SR.scan`, VM by `import_metadata` or `XenMachineVm` (Xen drivers kept); migration per disk by `VDI.pool_migrate`, the runner starting the next step while disks remain; stop: hard shutdown + destroy, PBD unplug/destroy + `SR.forget`, only objects with `other_config:backdafuckup.instant-recovery`. Checked against sm 3.2.12 (XCP-ng 8.3): `rpcinfo -s` falls back to portmapper v2, NFSSR tests port 2049 and mounts `<serverpath>/<sr-uuid>`; attach on XCP-ng 8.3 worked live against the server's NFS (rpcinfo fallback, port check, mount, write test); S8 passed live 2026-11-23 with dynamic VHDs: a Linux VM and a Windows computer booted, live migration disk by disk at about 35 MB/s (all blocks are allocated, so zeros are copied too: marking empty blocks unallocated is the next speed-up), stop and migrate leave nothing of ours in the pool); 2c recovery media, restore tool, bare-metal session; 2d optional: volume restore into the running computer, Wake-on-LAN, SQL log backups of physical SQL servers, dynamic disks.
7. **Phase 3 — Linux, then macOS:** a Linux agent on Agent.Core (LVM snapshot or blksnap through its interface, free space via the ext/XFS readers, folder mode via `Mover.VolumeTree`, P2V by initramfs drivers); macOS file-level from an APFS local snapshot (Full Disk Access by an MDM profile; signing and notarization open).

Each phase: tests green, admin guide and lab runbook updated, commit and deploy.

## 7. Risks

| Risk | Meaning | Mitigation |
|---|---|---|
| Every run reads all used data | Read I/O and CPU on each computer every night | Background priority; a CBT driver later. |
| Fixed chunks at disk offsets | Little deduplication between computers | Accepted (as with fixed-block products). |
| BitLocker data stored decrypted | The repository holds plain text (no repository encryption yet) | Stated in docs and UI. |
| Unsupported disk types (phase 1) | Dynamic disks, Storage Spaces, 4Kn → 512e | Warn and skip. |
| Disks over 2 TiB | Do not fit XCP-ng VHD storage | Restore validation. |
| Hive patching | No hive-log replay in DiscUtils | `RegFlushKey` before the snapshot; a dirty hive gets no patch, only a warning; S5 measures it. |
| Recovery media pin the server certificate | Fails after a certificate renewal | Pairing shows the fingerprint; documented. |

## 8. Tests
- **Unit (Linux CI):** `DiskReadPlan` with synthetic MBR/GPT layouts, unaligned partitions, gaps, the GPT backup header, exclusions, locked BitLocker; zero and short last chunks; `ChunkRecordEncoder` output decodes with `Storage.ChunkCodec`; `TreeStreamWriter` output reads with `FileTreeBuilder`; `PrehashedIngest` (base reuse, dedupe through `TryReuseChunk`, GC between offer and commit keeps the chunk, wrong hash fails, missing upload or coverage fails, audit sampling, replayed requests); `machine-v1` → `VSphereConfig`/`DevicesXml`; `XenMachineVm` call order against a fake XAPI; `WindowsBootFixup` on a fixture NTFS image with a generated SYSTEM hive; `ComputerCatchUp` with a fake clock; binding and re-enrollment; `RecoveryIsoWriter` read back.
- **Integration (Server.Tests):** an in-process fake agent speaking the protocol over a fixture disk image: full, then incremental uploading only changed chunks (counters); FLR browsing and restore to the agent; catch-up when the agent comes online; push install through a fake connector; restore to the vSphere and XCP-ng fakes.
- **Agent tests:** `MachineBackupRunner` with a fake platform over image files; HTTP faults and retries; agent restart in the middle.
- **Lab runbook, new section C:** a Windows 11 test VM added as a computer (full, incremental, off at the scheduled time → catch-up, reboot during a run), FLR, P2V to XCP-ng and vSphere with boot, instant recovery on both; then a real PC and a physical server (SQL Server, domain controller), bare metal to the same and to bigger hardware, media on UEFI and BIOS.

## 9. Docs
- `docs/admin-guide.md`: *Computers* page, computer jobs, catch-up, recovery media and the bare-metal procedure, P2V notes (activation, BitLocker, domain controllers), limits.
- `THIRD-PARTY-NOTICES.md`: no new dependency in phases 1–2; blksnap in phase 3 if used.
