# References for Settings per VM in Backup Jobs

## Similar Implementations

### Snapshot with memory, per VM (the one per-VM setting today)

- **Location:**
  - spec `../2026-11-10-1654-snapshot-with-memory/`;
  - `BackupJobObject.WithMemory` (`src/Backdafuckup.Server/Data/Entities.cs`), `JobObjectDto`
    (`src/Backdafuckup.Contracts/Api.cs`);
  - `OperationEndpoints.Apply` and `ValidateAsync`;
  - `BackupSessionRunner` (`VmBackupRequest`, `PrepareGuestAsync`);
  - the per-row switch in `JobEditor.razor`;
  - migration `20261110160235_AddSnapshotWithMemory`;
  - test `tests/Backdafuckup.Server.Tests/EngineIntegrationTests.Memory.cs`.
- **Relevance:** the path every new per-VM setting takes, from the editor through the API and the database to the
  backup.
- **Key patterns:**
  - a column on `job_objects` with a default;
  - the DTO field with a default value;
  - validation per job kind;
  - the engine test that sets the flag in the database.

### Databases that are not in the restore point (iSCSI disks in the guest)

- **Location:**
  - commit `dce2efa`;
  - `StoredGuestMetadata.NotInBackupReason` (`src/Backdafuckup.Server/Sql/StoredGuestMetadata.cs`);
  - `AgentQuiescer.NotInBackup` (`src/Backdafuckup.Server/Agents/AgentQuiescer.cs`);
  - `SqlSnapshot` (`src/Backdafuckup.Agent.Core/SqlSnapshot.cs`);
  - the warning loop in `BackupSessionRunner`.
- **Relevance:** databases on a disk left out of the backup must get the same treatment: crash consistency with a
  reason, no SQL catalog entry, not suspended by the SQL Server snapshot, a warning.

### Disks of an object listed as child items

- **Location:** `src/Backdafuckup.Kubernetes/KubernetesInventory.cs` (volume claims with their namespace as parent).
- **Relevance:** the shape of a VM's disks as the editor needs them. The disks come from a live endpoint instead, so
  that their ids equal the ids a backup uses.

### Excluded disks in the manifest and at restore

- **Location:**
  - `ManifestExcludedDisk` (`src/Backdafuckup.Core/Repository/Manifest.cs`);
  - `[NOBAK]` in `src/Backdafuckup.Xen/XenBackupSession.cs` (`ignore_vdis`);
  - `VSphereBackupSession.Classify`;
  - `RestoreSessionRunner` (`CreateEmptyDiskAsync`, `DiskStorage`);
  - `XenInstantRecovery`, `VSphereInstantRecovery`.
- **Relevance:** where job-level exclusion joins the existing marker path, and the five places the restore option
  touches.

### SQL Server log backup per VM

- **Location:**
  - `src/Backdafuckup.Server/Sql/SqlBackupService.cs`;
  - `SqlBackupScheduleEntity` (`src/Backdafuckup.Server/Data/SqlCatalogEntities.cs`);
  - `SqlRestoreSessionRunner`.
- **Relevance:** the schedule is already one row per (job, VM); per-VM settings plug in where the job's are read today.

## External reference (feature list only)

Veeam Backup & Replication user guide, public help center pages:
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_excludes_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_order_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_application_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_sql_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_oracle_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_postgresql_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_exclude.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_scripts_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vss_indexing_vm.html
- https://helpcenter.veeam.com/docs/vbr/userguide/backup_job_vbr_credentials_manage.html
