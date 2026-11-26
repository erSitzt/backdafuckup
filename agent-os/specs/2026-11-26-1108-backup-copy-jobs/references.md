# References for Backup Copy Jobs

## Tape jobs (the job model)

- **Entity:** `src/Backdafuckup.Server/Data/TapeEntities.cs` (`TapeJobEntity`: `SourceJobIds`, `Mode`, `IncludeSqlBackups`, `Schedule`, `AfterJobId`, last and next run).
- **Contracts:** `src/Backdafuckup.Contracts/Tape.cs` (`TapeJobRequestDto`, `TapeJobDto`).
- **API:** `Server/Tape/TapeCatalogEndpoints.cs`, `TapeCatalogService.SaveJobAsync`.
- **Queue:** `Server/Engine/SessionQueue.cs` (`EnqueueTapeBackupAsync`).
- **Scheduler and hooks:** `Server/Engine/EngineServices.cs`:
  - `JobScheduler`;
  - the "after job" hook in `SessionRunnerService.RunAsync`;
  - `HasCapacity`.
- **Runner:** `Server/Tape/TapeBackupRunner.cs`:
  - `SelectAsync`, `SelectSqlAsync`;
  - tasks per restore point through `TaskProgress`;
  - pins through `RestorePointAccess`.
- **Console:**
  - `Web/Pages/Jobs.razor` (tape jobs section);
  - `Web/Pages/Tape.razor` (tape job form);
  - `Web/Components/RestorePointTable.razor` ("on tape" pill);
  - `Web/Services/AuthState.cs` (session kind labels).
- **Home and metrics:** `Server/Home/HomeService.cs`, `Server/Engine/ScheduleOutlook.cs`, `Telemetry/BackupMetrics.cs` and `StateMetrics.cs`.

## Copying restore points

- **Chain mover:** `Server/ScaleOut/ChainMover.cs`.
  - `CopyPointAsync` and `CopySqlBackupAsync`: only missing chunks, stored records copied as they are, quick verify.
  - `Throttle`, `MeasureAsync`.
- **Tape restore:** `Server/Tape/TapeRestoreRunner.cs`, with new ids, a manifest adjustment and `CatalogAsync`.
  - Uses `Tape/Format/TapeSetReader.RestoreAsync`.
- **Repository transfer:**
  - `Core/Repository/RepositoryTransfer.cs` (`IRepositoryTransfer`, `IRestorePointImport`, `ISqlBackupImport`);
  - `Core/Repository/IBackupRepository.cs` (`IChunkLocator`: `PlanReadAsync`, `ReadStoredAsync`);
  - `Storage/LocalDirectoryRepository.Transfer.cs`;
  - `Storage/Remote/RemoteRepository.cs` (`RemoteImport`, `RemoteWriter.TryReuseChunksAsync`, `ReuseBatcher`).
- **Catalog:**
  - `Server/Data/Entities.cs` (`RestorePointEntity`, `ImportedFromTapeCopyId`);
  - `Server/Data/SqlCatalogEntities.cs` (`SqlBackupEntity`, `SqlBackupSetEntity`);
  - `Server/Sql/SqlBackupCatalog.cs`, `SqlCatalogBackfill.cs`;
  - `Server/Engine/BackupSessionRunner.cs` (`VmBackupTask.ApplyManifest`).
- **Startup recovery:** `EngineServices.cs` and `Server/Proxies/ProxyRepositoryReconciler.cs`.

## Retention

- **Backup jobs:** `BackupSessionRunner.ApplyRetentionAsync`, `Engine/CatalogDeletes.cs`, `ReleaseBaseTokensAsync`.
- **SQL:** `Server/Sql/SqlBackupService.ApplyRetentionAsync` (the window starts at the job's oldest restore point).
- **Garbage collection:** `Storage/LocalDirectoryRepository.cs` (`CollectGarbageAsync`, safety window, late marks), `Storage/PackStore.cs`.

## Windows and schedules

- `Server/ScaleOut/RebalancePlanner.cs` (`ScaleOutWindow`, `ScaleOutWindows.CurrentOrNext`/`EndIfInside`).
- `Server/Engine/ScheduleCalculator.cs` (`Next`, `FindZone`).

## Proxy paths

- **Repository protocol:**
  - `Storage/Remote/RepositoryCaller.cs` (`RepoOp`);
  - `RepositoryHost.cs` (`GrantWriter`, `AttachWriter`, `HandleLentAsync`).
- **Data port and movers:** `Proxy/ProxyDataPort.cs`, `Server/Proxies/ProxyMovers.cs`.
- **Proxy-local reads of stored chunks:** `Proxy/ProxyTapeArchives.cs` (tape on the proxy).

## Public documentation

- **ISO 8601 week numbering:** weeks start on Monday, and week 1 contains the first Thursday.
- **The current backup product's backup copy jobs and GFS:** from its public user guide only, as ideas.
