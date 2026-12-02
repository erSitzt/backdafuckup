# Plan: Settings per VM in backup jobs

## Context

On 2026-12-02 the user asked what Veeam allows per VM inside a backup job, then asked for a spec. Today the settings of one of our jobs apply to all of its VMs. The only exceptions are:
- "With memory", per VM;
- disks marked `[NOBAK]` in their name, which works on XCP-ng only.

Veeam (public user guide) offers per VM:
- exclusion of VMs and disks;
- the processing order;
- application processing settings: failure behaviour, copy-only, SQL, Oracle and PostgreSQL log handling, guest file exclusions, pre-freeze/post-thaw scripts;
- guest credentials;
- indexing.

The goal is to let administrators switch without losing these options. The scope (user, 2026-12-02) is the per-VM settings for what we already have per job, plus disk exclusion and order.

## Decisions (user, 2026-12-02)

- **In scope:**
  1. guest processing per VM: on/off, failure policy, mode (VSS or SQL Server snapshot), guest credential, SQL credential, copy-only. My design default: the job's switch stays the master, so per VM only "off".
  2. SQL log backup per VM: on/off, own log interval, the VM's excluded databases;
  3. disk exclusion per VM in the job editor;
  4. VM processing order.
- **Later, in their own spec:** pre-freeze/post-thaw scripts and guest file exclusions. Both need new agent functions.
- **Disks: an exclusion list.** The user picks the disks that are NOT backed up, or the mode "only the system disk". A disk added to the VM later is backed up automatically. `[NOBAK]` stays as a second way on XCP-ng.
- **Restore:** excluded disks are still created empty by default. A new option in the restore wizard and in instant recovery leaves them out instead (like Veeam's "Remove excluded disks from VM configuration", but decided at restore time).
- **UI:** 2–3 drafts of the per-VM settings as a private Artifact first. The user picks one, and the choice goes into shape.md before the UI is built.
- **Roadmap:** Phase 1, under "Web UI … on par with Veeam", next to "Snapshot with memory, per VM in the job".
- **Standards:** `console/help-and-hints` and `docs/manual-style`.

## Design

### Model and semantics
- **Where the overrides are stored:**
  - An EF owned type `Settings` on `BackupJobObject` (`src/Backdafuckup.Server/Data/Entities.cs:596-613`), one nullable column per setting, where null means "as in the job". It gets `Navigation(...).IsRequired()` and an initializer, so the transient objects from `ExpandSelectorsAsync` never have it null.
  - `GuestCredentialId` and `SqlCredentialId` are real foreign keys with SetNull, like `AppDbContext.cs:481,483`. The excluded disks are a jsonb list of `{Key, SourceDiskId, Name, CapacityBytes}`.
  - The migration follows `20261110160235_AddSnapshotWithMemory`.
- **Guest processing:**
  - The job's switch stays the master: a VM can only turn guest processing off. This is Veeam's model and avoids credentials and SQL schedules that exist only per VM.
  - Per VM: off, failure policy, mode (Vss or SqlSnapshot), guest credential, SQL credential, copy-only.
- **SQL log backup:**
  - Per VM: on or off (a VM may turn it on even when the job has it off), log interval, and excluded databases, which are added to the job's list.
  - The full and system schedules stay at job level. They are shown while any VM has log backup on.
- **Disks:**
  - Mode `All` (default), `SystemOnly`, or `Exclude` with a list of disks.
  - Disks are matched by `SourceDiskId`. `Key` is used only if name and size also match, and that logs a warning.
  - A disk the selection no longer finds is backed up, with the warning "exclusion is stale". A disk added later is backed up.
  - A selection that leaves no disk is refused.
- **Order:** `Order` already exists. The editor keeps it in a list (no more `Dictionary`, `JobEditor.razor:902`). New picks are appended. Order means start order, not finish order.
- **Kubernetes and computer jobs, label selectors and whole-cluster entries** get only the order. The server rejects settings on them.

### One resolver
- `EffectiveVmSettings.For(job, object, connectionKind, checkpointWithVss)` and `Deviations()` live in `src/Backdafuckup.Contracts` on plain records. The server maps entities to them, and the console uses the same code for chips, the summary and the session log.
- Every read site goes through it:
  - `BackupSessionRunner` `:802`, `:807`, `:824`, `:882`, `:894`;
  - `GuestProcessingService` `:49`, `:71`, `:106-107`, `:141-156`;
  - `SqlBackupService` `:119`, `:292`, `:359`, `:548`, `:611`, `:650-658`, `:694-704`;
  - `SqlRestoreSessionRunner` `:322-338`;
  - `CredentialUse`;
  - display: `ScheduleOutlook.cs:89`, `HomeService.cs:649`, `StateMetrics.cs:428`, `SqlEndpoints.cs:402-431`, `Jobs.razor:39,303`;
  - `OperationEndpoints.SqlNextRunsAsync`.
- Queries filter coarsely ("job on, or any object turns it on"), then resolve per VM in memory.
- This fixes on the way that `ScheduledFullDatabasesAsync` ignores WithMemory (`SqlBackupService.cs:650`).

### API
- `JobObjectDto` gets `Settings` (`JobObjectSettingsDto`, nullable fields).
- GET returns the raw overrides, never effective values. On PUT, a missing `settings` keeps the existing overrides of that NativeId (old cached consoles, the JsonObject round trip in `ApiIntegrationTests.DirectSources.cs:161`), and `{}` clears them.
- **Validation** (`OperationEndpoints.ValidateAsync`):
  - settings only on VM objects of XCP-ng and vSphere jobs;
  - no duplicate NativeIds;
  - credential kinds;
  - a SQL credential is required when a VM's effective mode needs one;
  - a VM may have log backup in only one job.
- **New endpoint** `GET /api/connections/{id}/vms/{nativeId}/disks`, read live from the provider. It returns the same identity a backup uses: vSphere `RootUuid` and controller slot, XCP-ng VDI uuid and userdevice, plus the bootable flag and size. It goes into `EndpointRoles` as Administer.
- **`CredentialUse`** also names the VMs whose own credential is the one being deleted.

### Backup
- **Guest:** `GuestProcessingService.PrepareAsync(job, vm, …)` takes the resolved settings. `AgentQuiescer` stays as it is. The session log has one line per VM that deviates, e.g. "settings of this VM differ from the job: failure policy Fail VM, guest credential 'x'".
- **SQL:**
  - The schedule rows (`SqlBackupScheduleEntity`) of VMs that left the job or turned log backup off are removed.
  - On save, `NextLogUtc` becomes min(next, now + new interval).
  - Excluded databases under SQL Server snapshot without copy-only: the editor and the session log warn that they still get a full backup in their history.
- **Disks:**
  - `VmBackupRequest` carries the selection.
  - XCP-ng adds it to `ignore_vdis` (same path as `[NOBAK]`, `XenBackupSession.cs:110-131`). Before 8.3, and with memory checkpoints, the snapshot takes all disks and discards the excluded ones unread, as the memory path already does (`Discard`).
  - vSphere does not read them, and HotAdd attaches only the disks it reads. The snapshot still contains them, which the manual names.
  - A disk that is included again starts with a full.
  - `IVmStorageLocator.GetVmStorageIdsAsync` leaves excluded disks out when grouping for storage snapshots.
  - `ManifestExcludedDisk` gets a `Reason`: Job, Marker or Unsupported, plus `Bootable` on vSphere too.
  - "Only the system disk": the agent's boot or system disk if the volumes can be mapped to VM disks (spike S1), else the bootable VBD on XCP-ng and the first disk in boot order on vSphere. The log names the chosen disk.
- **Databases on excluded disks:**
  - If spike S1 maps guest volumes to VM disks (vSphere disk UUID as the serial, the XCP-ng VBD), databases and NTDS on excluded disks take the iSCSI path from `dce2efa` (`StoredGuestMetadata.NotInBackupReason`, `AgentQuiescer.NotInBackup`): not in the restore point, no catalog entry, a warning.
  - Without a mapping, the session warns that databases on excluded disks are not in the restore point.

### Restore
- **The option** "Leave out disks that are not in the backup" is off by default. It is in the restore wizard and in instant recovery, and applies at five sites:
  - `RestoreSessionRunner.cs:287-293,595`;
  - `XenRestoreSession.cs:62`;
  - `VSphereRestoreSession.cs:97`;
  - `XenInstantRecovery.cs:140-162`;
  - `VSphereInstantRecovery.cs:131-147`.
- **It is refused** when resuming from memory (`RestoreSessionRunner.cs:382`).
- **Warnings:**
  - when "replace the original" deletes disks that were never backed up;
  - Linux mounts of left-out disks need `nofail`;
  - instant recovery of a point whose boot disk was excluded.
- **Restore to the original location** (`RestoreSessionRunner.cs:449-466`) remaps the `SourceDiskId`s of excluded disks with the restore's disk mapping. If the restored VM is already in the job, its existing row keeps its settings, and the log says so.

### Console (layout from the chosen draft)
- **Step 1:**
  - a list of the selected VMs with up/down;
  - "differs from job" chips;
  - per-VM settings in three parts: Guest processing, SQL Server, Disks. The disk part is loaded from the new endpoint.
  - Fields that inherit show the job's value.
- **Summary:** lists the deviations.
- **The job-level panels** say "N VMs differ".
- **Restore wizard and instant recovery:** the new option with its warnings.
- **Hints** follow `help-and-hints`.

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-12-02-1238-per-vm-job-settings/`:
- `plan.md`: this plan.
- `shape.md`:
  - scope, the decisions above, what is out and later;
  - the Veeam feature list from the public user guide as the comparison;
  - the review's edge cases.
- `standards.md`:
  - `console/help-and-hints` and `docs/manual-style` in full;
  - plus fail loudly with context, placeholders only, nothing from purchased products, tests with `nice -n 19 ionice -c 3`.
- `references.md`:
  - the `WithMemory` path end to end (spec `2026-11-10-1654-snapshot-with-memory`);
  - the iSCSI NotInBackup path (`dce2efa`);
  - `KubernetesInventory.cs:173`;
  - `EngineIntegrationTests.Memory.cs`;
  - the Veeam help pages (URLs only).
- Roadmap: a sub-item in Phase 1 under "Web UI … on par with Veeam". Commit.

### Task 2: UI drafts (Artifact), the user picks
2–3 variants with fictional data:
- **A:** an ordered list of the selected VMs, with a settings dialog per VM in three tabs.
- **B:** a table of the selected VMs, one column per setting, where each cell shows "job" or the override; several rows can be edited at once.
- **C:** a list with a side panel; inherited fields are grey, with "override" per field.

Each shows the disk part, the order and the summary. The choice and a screenshot go into `shape.md`/`visuals/`. Commit. The backend tasks go on meanwhile; Task 7 waits for the choice.

### Task 3: P1, the resolver, order and editor list (no behaviour change)
- The resolver in Contracts, every read site above routed through it, and the WithMemory SQL fix.
- Order: a sequential starter loop in `BackupSessionRunner` (wait for a slot, then start). The editor keeps its order in a list.
- **Tests:**
  - table-driven resolver tests;
  - order of `BeginBackup` with MaxParallelVms 1 and 2, and across retries;
  - the full suite unchanged.
- Deploy.

### Task 4: P2, model, API, guest and SQL per VM
- Entity, migration, DTO, validation, `Apply`, `CredentialUse`.
- Guest and SQL per VM: deviation log lines, schedule rows cleaned up, `NextLogUtc` on save, the warning for excluded databases.
- **Tests:**
  - **API:** the round trip keeps overrides; a PUT without `settings` keeps them and `{}` clears them; invalid combinations are refused (settings on Kubernetes or computers, missing SQL credential, log backup in two jobs); credential deletion is blocked by a per-VM use.
  - **Engine** (`FakeGuestAgent`):
    - VM A with Fail VM fails, VM B with the job default warns;
    - one VM with SQL snapshot next to one with VSS;
    - a per-VM credential is used for the push install;
    - WithMemory wins.
  - **SQL service with a fake clock:** per-VM interval and opt-in, the union of excluded databases, removed rows.
- Deploy.

### Task 5: P3, disk exclusion in the backup
- **Spike S1 on the lab:** map guest volumes to VM disks, on the vSphere Windows test VM and on a Windows VM on XCP-ng.
- The disks endpoint and the provider changes (XCP-ng `ignore_vdis` and the discard fallback, vSphere not read and not attached), storage grouping, manifest `Reason`/`Bootable`, the system disk, databases on excluded disks (by S1), and the remap after restore to the original location.
- **Tests:**
  - `ignore_vdis` contents;
  - before 8.3 the disk is discarded, not read;
  - no disk left is refused;
  - a changed uuid is backed up with a warning;
  - a re-included disk gets a full;
  - endpoint identities equal backup identities on a vSphere VM with a snapshot;
  - databases on an excluded disk are not in the catalog.
- Deploy.

### Task 6: P4, the restore and instant recovery option
- The five sites, the refusal when resuming from memory, the warnings.
- **Tests:** each site with the option on and off; the refusal; the warning for an excluded boot disk.
- Deploy.

### Task 7: P5, console and manual (after the choice in Task 2)
- Job editor per the draft, the restore wizard and instant recovery option.
- The first bUnit tests for JobEditor:
  - untouched VMs keep their settings;
  - up/down;
  - the per-VM part is hidden for Kubernetes and computer jobs;
  - chips and summary come from `Deviations()`.
- **Manual:**
  - `backup-jobs.md` ("Settings per VM", order);
  - `xcp-ng-pools.md` (`[NOBAK]` and the job);
  - `vsphere.md` (excluded disks stay in the snapshot);
  - `guest-agents.md`;
  - the SQL Server chapter;
  - the restore and instant-recovery chapters;
  - page help for the job editor;
  - glossary terms if needed.
- Deploy.

### Task 8: Live tests and wrap-up
- **On the test installation**, with jobs only in the lab and test scope:
  - **vSphere, the Windows test VM:** Fail VM for one VM; exclude a disk; restore with and without the option.
  - **XCP-ng:** an existing lab VM with several disks; no disks are created or deleted in the pool.
  - **SQL:** log backup only on one lab SQL Server VM, with its own interval.
  - **Order:** with MaxParallelVms 1.
- Runbook rows, roadmap "done", commit, deploy.

**Each task:**
- full suite green (niced);
- scan for internal names before each commit;
- commit;
- deploy once no session runs;
- nothing pushed without an explicit request.

## Verification
- **Unit:** resolver and `Deviations()`, disk matching (uuid, then Key with name and size), the order starter, the SQL schedule.
- **API integration:** round trip and PUT semantics, validation, CredentialUse, the disks endpoint, roles (the `EndpointRoles` test stays green).
- **Engine integration:** guest per VM, SQL per VM, disk exclusion in the manifest, restore and instant recovery with and without the option, order.
- **bUnit:** JobEditor per-VM part and order, restore wizard option.
- **Live (Task 8):** session logs show the deviations and the excluded disks, the restore creates or leaves out the disk, the SQL log chain runs only on the chosen VM, and start order follows the list.
