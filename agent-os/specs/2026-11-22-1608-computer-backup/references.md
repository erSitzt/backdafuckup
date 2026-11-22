# References for Computer Backup

## In this repository

### Agent
- **Guest agent:** `src/Backdafuckup.Agent` (Windows service, `Program.cs`, `WindowsHostInfo.cs`, `NativeVss.cs`), logic in `src/Backdafuckup.Agent.Core` (`AgentRunner` long poll, update, work slot; `CommandExecutor`; `ServerCertificatePin`), DTOs and routes in `src/Backdafuckup.Agent.Protocol/AgentProtocol.cs`.
- **Agent uploads to the server:** SQL backups, `Agent.Core/SqlJobs` (`SqlBackupLane`, `HttpBackupSink.UploadAsync`) → `Server/Sql/SqlBackupReceiver`; the pattern for authenticated, idempotent agent uploads (`AuthenticateCachedAsync`, per-job receiver bound to the agent).
- **Agent downloads from the server:** publish blocks, `Agent.Core/Publishing/PublishBlockSource` (`GET publishes/{id}/disks/{n}/blocks/{b}`); reused by the bare-metal restore tool.
- **VSS:** `native/bdfu-vss/bdfu-vss.cpp` (requester with writer handling: `bdfu_vss_prepare`, `freeze`, `thaw`, `abort`; its own provider makes no shadow copy). New system-provider exports go beside them.
- **Raw disk reads on Windows:** `src/Backdafuckup.Proxy` (`WindowsBlockDevices`, `AlignedDiskDevice`: `\\.\PhysicalDriveN`, unbuffered, aligned) and `src/Backdafuckup.Tape/Scsi/WindowsScsi.cs` (`CreateFileW`, `DeviceIoControl`, `IOCTL_STORAGE_QUERY_PROPERTY`).
- **Install:** `Server/Agents/AgentDeployer.cs` (SMB `ADMIN$` + svcctl; `Deploy(addresses, …)`), `AgentPackages.WriteSetupZipAsync` (setup package with token), `AgentInstaller`.
- **Agent ↔ object:** `Server/Agents/AgentService.cs` (`ApplyHostInfoAsync`, `FindForVmAsync`, `WaitForVmAsync`).

### Server
- **Jobs and sessions:** `Server/Engine/BackupSessionRunner.cs` (`VmBackupTask`, `BackupDiskAsync`, `ApplyManifest`, retention), `SessionQueue.cs`, `EngineServices.cs` (`JobScheduler`, `SessionRunnerService.HasCapacity`), `ScheduleCalculator.Previous/Next`.
- **Providers:** `Core/Hypervisor/IHypervisorProvider.cs` (`IHypervisorSession`, `IVmBackupSession`, `IVmRestoreSession`), `Core/Hypervisor/Model.cs` (`HypervisorKind`, `VmDescriptor`, `VmRestorePlan`), `Server/Engine/ConnectionKinds.cs`.
- **Data mover:** `DataMover/DiskBackupPipeline.cs` (counters, progress, base index), `Core/DataMover/Abstractions.cs`.
- **Repository:** `Core/Repository/IBackupRepository.cs` (`IRepositoryWriter`), `Core/Repository/ChunkId.cs` (SHA-256 of the plaintext), `Storage/LocalDirectoryRepository.Io.cs` (`ChunkWriterBase.TryReuseChunk`, `StoreEncodedChunkAsync`: existence check that protects the chunk for the writer's commit, and storing a checked `BDCK` record as it is).
- **File trees:** `Mover` `MoverTreeWriter` / `VolumeTree` (`BDFUTRE1`, `BDFUPRV1`), `Server` `FileTreeBuilder`, `Core/Repository/Manifest.cs` (`ManifestFileTree`).
- **File-level restore:** `Server/FileRestore/FileRestoreMounts.cs`, `FileLevel/GuestImage.cs` (MBR/GPT, NTFS, `MountedDevices`), `FileRestoreSessionRunner.cs`.
- **Restore as VM:** `Server/Engine/RestoreSessionRunner.cs` (`CheckKindAsync`, `RestoreImageAsync`), `Xen/XenRestoreSession.cs` (`import_raw_vdi`, `import_metadata`), `VSphere/VSphereRestoreSession.cs`, `VSphereVmSpecBuilder.cs`, `VSphereBackupSession.cs` (`VSphereConfig`).
- **Instant recovery:** `InstantRecovery/InstantRecoveryFileSystem.cs` (namespace, base files, overlay), `RestorePointBaseImage.cs`, `Server/InstantRecovery/NfsServerHost.cs`, `InstantRecoverySessionRunner.cs`, `VSphere/VSphereInstantRecovery.cs`.
- **Throughput:** `Server/Engine/SessionQueue.cs` (`SessionTracker` samples), session page chart.

## Public documentation
- Microsoft Learn: VSS requester (`IVssBackupComponents`: `InitializeForBackup`, `SetContext(VSS_CTX_BACKUP)`, `SetBackupState`, `AddToSnapshotSet`, `DoSnapshotSet`, `GetSnapshotProperties`, `BackupComplete`), the Microsoft software shadow copy provider, shadow storage (`vssadmin`).
- Microsoft Learn: `FSCTL_GET_VOLUME_BITMAP`, `FSCTL_GET_RETRIEVAL_POINTERS`, `IOCTL_DISK_GET_DRIVE_LAYOUT_EX`, `IOCTL_DISK_SET_DRIVE_LAYOUT_EX`, `IOCTL_DISK_CREATE_DISK`, `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`, `IOCTL_DISK_GET_LENGTH_INFO`, `FILE_FLAG_NO_BUFFERING`, `RegFlushKey`, `SetThreadExecutionState`, `THREAD_MODE_BACKGROUND_BEGIN`.
- Microsoft Learn: Windows RE ("Customize Windows RE", `reagentc`), Windows PE (`wpeinit`, `drvload`, `winpeshl.ini`), DISM API (`DismMountImage`, `DismUnmountImage`), `bcdboot`, `bcdedit /createstore`; non-authoritative restore of a domain controller ("Database restored from backup").
- ECMA-119 (ISO 9660), Joliet, the El Torito bootable CD specification (BIOS and UEFI entries).
- XCP-ng / XenServer: XAPI (`VM.clone`, `VBD.create`, `VIF.create`, `SR.introduce`, `PBD.create/plug`, `SR.scan`, `VDI.pool_migrate`), the NFS storage repository and the VHD format (Microsoft's VHD specification).
- vSphere Web Services API (`VirtualMachineConfigSpec`, `VirtualLsiLogicSASController`, `VirtualAHCIController`, `VirtualE1000e`).
- Veeam Agent for Microsoft Windows user guide (public): behaviour comparison only (backup modes, recovery media, missed-backup handling).
- Linux (phase 3): LVM snapshots (`lvcreate -s`), the blksnap project (GPL-2.0, used through its interface); macOS (phase 3): `tmutil localsnapshot`, `mount_apfs -s`.
