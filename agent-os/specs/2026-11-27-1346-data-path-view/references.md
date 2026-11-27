# References for the Data Path View

## Where routes are decided

- **Backups:** `src/Backdafuckup.Server/Engine/BackupSessionRunner.cs`.
  - `BackupDiskAsync`: `holder`, `nbdHolder`/`nbdOthers`, `readerOptions`, the four branches.
  - `NbdOnProxiesAsync`, `RunOnProxyAsync`, `MoverAsync`.
  - Progress: `ReportProgress`, `UpdateProgressAsync`, `ProxyProgress`.
- **XCP-ng and vSphere readers:**
  - `src/Backdafuckup.Xen/XenBackupSession.cs`: transport choice; `overview.InterfaceNames` maps NBD endpoints to
    networks.
  - `src/Backdafuckup.VSphere/VSphereBackupSession.cs`: HotAdd proxy, direct, deferred.
- **Array snapshots:** `src/Backdafuckup.Server/Arrays/ArraySnapshotService.cs` (proxy choice);
  `src/Backdafuckup.Proxy/ProxyDirectDiskBackup.cs`.
- **Copy jobs:**
  - `src/Backdafuckup.Server/Copy/CopyPaths.cs`: `CopyRoute`, `CopyPath`.
  - `src/Backdafuckup.Server/Copy/CopySessionRunner.cs`: `Routes`, bytes per path.
  - Moves: `src/Backdafuckup.Server/ScaleOut/ChainMover.cs`.
- **Tape:** `src/Backdafuckup.Server/Tape/TapeSetWriter.cs` (`HostedHere`, `WriteArchiveOnProxyAsync`, `BytesProgress`).
- **Restores:** `src/Backdafuckup.Server/Engine/RestoreSessionRunner.cs`.

## Live updates and persistence

- `src/Backdafuckup.Server/Engine/SessionQueue.cs`: `SessionTracker` (`UpdateTaskAsync`, `RollUpAsync`, 10 s
  samples).
- `src/Backdafuckup.Server/Api/OperationEndpoints.cs`: SignalR hub and `SignalRLiveNotifier`; `/api/sessions/{id}/…`
  endpoints.
- `src/Backdafuckup.Contracts/Live.cs`: `ILiveClient`, `LiveGroups`, `TransferMetricsDto`.
- `src/Backdafuckup.Server/Data/Entities.cs`: `SessionEntity` (jsonb `Metrics`).
- Migration with a jsonb column: `20261102101713_AddTransferMetrics`.

## Interfaces

- `src/Backdafuckup.Server/InstantRecovery/InstantRecoverySessionRunner.cs`: `RemoteHostFor`, the route lookup by a
  UDP connect.
- `src/Backdafuckup.Proxy/ProxyAgentClient.cs`: `ProxyHostInfo` (addresses today).
- `src/Backdafuckup.ProxyAgent/Program.cs`: where the hello is built.
- `src/Backdafuckup.Server/Proxies/ProxyAgents.cs`: hello handling, `DataPort()`.

## Console

- `src/Backdafuckup.Web/Pages/SessionDetail.razor`: tiles, disks (transport column), objects.
- `src/Backdafuckup.Web/Components/ThroughputChart.razor`: the console's only SVG component, CSS tooltips.
- `src/Backdafuckup.Web/Pages/Settings.razor`: tabs with switches.
- `src/Backdafuckup.Web/Services/AuthState.cs`: `LiveConnection`.
