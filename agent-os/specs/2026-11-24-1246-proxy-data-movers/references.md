# References for Proxy Data Movers

## Repository
- **Interfaces:** `src/Backdafuckup.Core/Repository/IBackupRepository.cs` (`IBackupRepository`, `IChunkReader`, `IRestorePointReader`, `IRepositoryWriter`, `IChunkLocator`), `RepositoryTransfer.cs` (`IRepositoryTransfer`, imports), `SqlBackups.cs`.
- **Implementation:** `src/Backdafuckup.Storage/LocalDirectoryRepository*.cs`, `PackStore.cs`, `Packs.cs`, `AtomicFile.cs`, `FileSystemSync.cs`: owner lock, stripe locks, GC protection (`_protected`, `_lateMarks`), commit order, pack repack.
- **Server side:** `Server/Engine/EngineInfrastructure.cs` (`RepositoryManager`), `RestorePointAccess.cs`, `RestoreSessionRunner.cs` (maintenance), `Telemetry/StateMetrics.cs`, `Api/InfrastructureEndpoints.cs` (create, import, state), `ScaleOut/*` (placement, `ChainMover`, volume probes), `Tape/TapeSetWriter.cs`, `Tape/TapeRestoreRunner.cs`.

## Data movers
- **Pipeline:** `src/Backdafuckup.DataMover/DiskBackupPipeline.cs` and `.Prehashed.cs` (depends only on Core).
- **Hash first:** `src/Backdafuckup.Agent.Protocol/MachineProtocol.cs`, `Server/Computers/MachineBackups.cs`, `Agent.Core/Machine/MachineBackupRunner.cs`, `Storage/ChunkCodec.cs` (`BDCK` records).
- **Backup runner:** `Server/Engine/BackupSessionRunner.cs` (`VmBackupTask`, `BackupDiskAsync`).
- **Source readers:** `VSphere/VSphereBackupSession.cs` + `VSphereHotAdd.cs` (HotAdd through a proxy), `Server/Arrays/ArraySnapshotService.cs` + `ArrayDiskReaders.cs` (SAN snapshot LUNs; LVHD in `Backdafuckup.Lvhd`, VMFS in `Backdafuckup.Vmfs`), `Xen/XenBackupSession.cs` (NBD, HTTP export).

## Proxies
- **Agent and protocol:** `src/Backdafuckup.ProxyAgent/Program.cs`, `src/Backdafuckup.Proxy/ProxyAgentClient.cs`, `ProxyAgentProtocol.cs`, `BlockDevices.cs`, `Windows/*`; server `Server/Proxies/ProxyAgents.cs`, `TunnelStream.cs`, `Api/ProxyEndpoints.cs`.
- **Channels:** NBD tunnels over `WebSocketStream` (binary data path), the tape channel (`Proxy/ProxyTapeRole.cs`, `Server/Tape/ProxyTapeChannels.cs`; off by default, capability flag, state after every hello).
- **SAN preparation:** `Proxy/San.cs`, `SanPreparation.cs`, `Windows/WindowsIscsi.cs` (the agent makes settings itself, through `systemd-run` under the hardened unit).
- **Tests:** `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.ProxyTape.cs` and `.Proxies.cs` (in-process proxy agent), `tests/Backdafuckup.Storage.Tests` (GC concurrency), `tests/Backdafuckup.Proxy.Tests` (`SanPreparationTests`, Windows scripts).

## Public documentation
- Microsoft: iSCSI initiator cmdlets (`Connect-IscsiTarget`, `Get-IscsiTarget`), Storage cmdlets (`Initialize-Disk`, `New-Partition`, `Format-Volume`), ReFS, `MoveFileEx` (`MOVEFILE_WRITE_THROUGH`).
- Linux: open-iscsi (`iscsiadm`, node startup), `systemd.mount`, XFS (`mkfs.xfs`, `xfs_repair`), `blkid`/`wipefs`.
- The behaviour of the current backup product's proxies and repository servers, from its public user guide only.
