# Settings per VM in Backup Jobs — Shaping Notes

## Scope

A VM in a backup job can have settings of its own, so a job does not have to be split just because one VM needs other
guest processing, another SQL Server log backup, fewer disks or an earlier start. Everything not set for a VM comes from
the job, as today.

**In:**
- **Guest processing per VM:** turn it off for this VM; failure policy; mode (VSS or SQL Server snapshot); guest
  credential; SQL Server credential; copy-only. The job's switch stays the master: a VM cannot turn guest processing on
  when the job has it off.
- **SQL Server log backup per VM:** on or off (a VM may turn it on even when the job has it off); its own log interval;
  databases of this VM to leave out (added to the job's list). The full and system schedules stay at job level.
- **Disk exclusion per VM in the job editor:** an exclusion list, or "only the system disk". A disk added to the VM later
  is backed up. The `[NOBAK]` marker in a disk name stays as a second way on XCP-ng.
- **Restore option:** excluded disks are created empty as today, or left out when the user chooses so in the restore
  wizard or in instant recovery.
- **Order:** the VMs of a job start in the order of the list.

**Not in (later, own spec):**
- pre-freeze and post-thaw scripts per VM (needs running scripts in the guest through the agent);
- guest file and folder exclusions (needs hiding files in the snapshot);
- per-object settings for Kubernetes namespaces (e.g. volumes to skip) and computers (e.g. folders per computer); those
  jobs get only the order;
- Oracle and PostgreSQL log handling, guest file indexing (we have neither).

## Why

The user asked on 2026-12-02 what Veeam allows per VM in a backup job, then for a spec. The product goal is a console on
par with Veeam so admins can switch easily. Today only "with memory" is per VM; everything else applies to the whole job.

### Veeam's per-VM settings (public user guide, VMware backup job)

- **Virtual Machines step:**
  - exclude VMs from containers;
  - exclude disks per VM (all disks, 0:0 only, or chosen IDE/SCSI/SATA disks), optionally removing them from the VM
    configuration;
  - templates per container;
  - processing order (Up/Down, only for VMs added on their own).
- **Application-aware processing, per VM:**
  - **General:** require success / ignore failures / disable; process transaction logs or copy only; persistent agent.
  - **SQL:** account; truncate / do not truncate / back up logs every N minutes; log retention; log shipping servers.
  - **Oracle:** account; archived logs kept or deleted by age or size; log backup; retention.
  - **PostgreSQL:** account and authentication; WAL backup.
  - **Exclusions:** guest files and folders, excluded or included only.
  - **Scripts:** pre-freeze and post-thaw scripts, required, ignored or off.
- **Guest OS credentials per VM, and indexing per VM.**

Veeam's own note that VSS still processes disks excluded from the backup is the same trap our iSCSI fix (`dce2efa`)
closed for disks the guest connects itself.

## Decisions

- **User, 2026-12-02:**
  - Scope as above. Scripts and guest file exclusions are a later spec.
  - Disks as an exclusion list, so nothing is lost silently when a disk is added.
  - Leaving excluded disks out is a restore-time option, not a job setting.
  - The per-VM part of the job editor is drafted first as 2–3 variants; the user picks one (recorded below).
  - Roadmap: Phase 1, under "Web UI … on par with Veeam".
  - Standards: `console/help-and-hints` and `docs/manual-style`.
- **Design defaults (mine, after a review of the code):**
  - Overrides are stored per job object as nullable columns (null: as in the job). Credentials stay real foreign keys,
    so a credential in use by a VM cannot be deleted.
  - One resolver in the contracts computes a VM's effective settings and its deviations; the server, the session log
    and the console use the same code.
  - On save, a job object without `settings` keeps its overrides (old consoles, scripts that GET and PUT a job); `{}`
    clears them. GET returns only the overrides, never effective values.
  - Disks are matched by their source disk id; the slot (Key) counts only with the same name and size. A disk the
    exclusion no longer finds is backed up, with a warning.
  - Order is the start order, not the finish order.

## Edge cases from the review

- **Database filters:** several queries filter jobs on `SqlBackup.Enabled` in SQL. They become "job on, or any VM turns
  it on", then resolve per VM.
- **WithMemory:** native full backups of SQL Server 2022 databases are skipped on memory VMs because the code assumes the
  SQL snapshot is their base. The resolver fixes this.
- **SQL Server snapshot and excluded databases:** the snapshot suspends every database. Without copy-only, databases
  left out of our log chain still get a full backup in their history; warn.
- **Database files on an excluded disk:** the point would claim application consistency for data it does not hold.
  If the agent can map volumes to VM disks (spike S1), they take the path of the iSCSI fix. Otherwise, warn.
- **System disk:** on vSphere only `scsi0:0` counts as bootable today; SATA, NVMe and IDE boot disks would be wrong.
  Prefer the agent's boot and system disk, and log the chosen disk.
- **XCP-ng before 8.3:** `ignore_vdis` is not available. Snapshot all disks and discard the excluded ones unread.
- **Storage snapshots:** VM grouping must leave out the excluded disks, or a VM is refused from a group because of a
  disk that is not even read.
- **vSphere:**
  - Excluded disks stay in the VM snapshot (delta growth).
  - HotAdd attaches only the disks that are read.
  - A disk that is included again gets a full.
- **Restore:**
  - leaving disks out is refused when resuming from memory;
  - warn when "replace the original" deletes disks that were never backed up;
  - Linux mounts need `nofail`;
  - instant recovery of a point whose boot disk was excluded does not boot.
- **Restore to the original location:**
  - job object rows are renamed in place, so the excluded disks' source ids are remapped;
  - if the restored VM is already in the job, its row keeps its settings.
- **SQL schedule rows:**
  - rows of VMs that left the job or turned log backup off are removed;
  - a shorter interval takes effect at once;
  - a VM may have log backup in only one job.
- **Validation:**
  - the server rejects settings on Kubernetes, computer, label-selector and whole-cluster entries;
  - duplicate VMs are rejected;
  - a SQL Server credential is required where a VM's mode needs one.
- **Order:**
  - the editor kept its selection in a dictionary, so not even click order was kept; it becomes a list.
  - Kubernetes namespaces matched by labels always run after named ones.
- **Not affected:** copy and tape jobs (manifests travel with the copy), retries (settings are read again by VM), and
  readers limited to object groups (job edits need the Administrator role).

## Chosen UI draft

(Filled in after Task 2.)

## Context

- **Visuals:** the drafts of Task 2 (see `visuals/`).
- **References:** see `references.md`.
- **Product alignment:** Phase 1, "Web UI … on par with Veeam, so admins can switch easily".

## Standards Applied

- `console/help-and-hints`: the per-VM part, chips and the restore option get their hints, notes and warnings the
  standard way.
- `docs/manual-style`: the chapters on backup jobs, XCP-ng pools, vSphere, guest agents, SQL Server, restore and
  instant recovery are extended.
