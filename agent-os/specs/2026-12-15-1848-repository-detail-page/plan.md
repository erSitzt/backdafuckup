# Plan: Repository detail page and deleting backups from a repository (spec 2026-12-15-1848-repository-detail-page)

## Context

On 2026-12-15 the user asked whether repositories can be browsed, and how a comparable product does it.

**What exists**
- **Backups** (`/backups?repo=<id>`) lists a repository's restore points, grouped by backup job, by copy job and
  "Without job". It shows points, stored size and restore, and deletes single points.
- Since 96ac801 (pushed 2026-12-15), the repository list links its restore point count to that page.
- Only scale-out repositories have a detail page (`ScaleOut.razor`: Extents, Chains, Settings). A simple repository
  has no page.
- Deleting is point by point. The cleanup on 2026-12-15 deleted 268 points by script and caused 162 maintenance
  sessions.

**The comparable product** (public docs; no vendor names in committed texts)
- The Backups node per job shows repository, points and size. Properties show the files and the points per VM.
- Orphaned and imported backups have their own nodes.
- "Delete from disk" removes a whole backup.

**User decisions (2026-12-15)**
- A detail page for every repository: an overview, plus content per job, copy job and "Without job" with objects,
  points, SQL backups, stored size, share and newest point. Rows lead to the filtered Backups page. A scale-out
  repository keeps its Extents, Chains and Settings tabs.
- Deleting whole backups goes into this spec. Scopes: all points of a job, of an object, or all points without a job,
  in this repository.
  - It runs as one session, with a preview of count and size first.
  - It skips immutable points, pinned points and points used by an instant recovery, each with its reason.
  - One garbage collection runs at the end.
- No visuals. The layout follows the scale-out page and the Backups groups.
- Standards: `console/help-and-hints` and `docs/manual-style`.

## Design

### A. Contents API
`GET /api/repositories/{id}/contents` (ReadOnly, like `/chains`) returns `RepositoryContentsDto`.
- **Totals:** restore points, objects, SQL backups, ≈ stored (sum of `NewStoredBytes`), logical bytes, the data
  reduction (logical / stored), and points being deleted.
- **Last maintenance:** the newest `RepositoryMaintenance` session of the repository or its extents (time, state,
  summary, id).
- **Groups** (`job` / `copy` / `none`), each with: name, whether the job still exists, objects, points, SQL backups,
  ≈ stored, logical bytes, oldest and newest. Grouping is as on the Backups page:
  - an existing backup job;
  - a copy job (existing or removed);
  - everything else is "Without job".
- **Objects** within a group: native id, scope (the platform id for non-VMs), name, object kind, points, SQL backups,
  ≈ stored, oldest and newest. For a scale-out repository, also the extent names.
- **Which points count:** only `Available` ones. For a scale-out id, all its extents; for an extent id, only that
  extent.
- **Implementation:** a new `RepositoryContents` (Server/Api). It aggregates in SQL, like `ScaleOutChains.LoadAsync`
  and `BackupVms.ListAsync`, and reuses `ScaleOut.RepositoryGroups` for extents.

### B. Deleting backups
- **Request:** `DeleteBackupsDto(Guid? JobId, Guid? CopyJobId, bool WithoutJob, string? ObjectNativeId, string? Scope)`.
  Exactly one of job, copy job or without-job; the object is optional.
- **Preview:** `POST /api/repositories/{id}/delete-backups/preview` (Administer) returns `DeleteBackupsPreviewDto`.
  - It counts the points to delete and their ≈ stored size.
  - It lists the skipped points with reasons, using the same checks as the single DELETE:
    `ImmutableUntilUtc` in the future; `InstantRecoveryCatalog.FindUseAsync`; a running copy that pins the point,
    where it is known.
- **Start:** `POST /api/repositories/{id}/delete-backups` (Administer) with the same body plus `ExpectedCount`.
  - A count that has changed gives 409 with the new numbers.
  - Otherwise it enqueues one maintenance session per affected repository or extent, with
    `MaintenanceRequest.DeletePoints`, and then marks the points with `CatalogDeletes.MarkRestorePointAsync`.
  - It returns the session ids.
- **Maintenance runner** (`MaintenanceSessionRunner.RunAsync`): first deletes the listed points, then the
  copy-hold check, then GC as today.
  - Per point it runs the shared `RestorePointDeletion.DeleteAsync`: mark if still available, delete from the
    repository, release change tokens, remove from the catalog.
  - That code is taken out of `DELETE /api/restore-points/{id}`, which then calls it and enqueues maintenance as
    before.
  - Pinned or immutable points found at run time are unmarked and logged as warnings. Points already gone count as
    done.
  - The log has one line per point. The summary reads "N restore point(s) deleted, M skipped; X chunk(s) removed,
    Y freed".
  - The session name is "Delete N restore point(s) from <repo>".
- **Queue merging** (`SessionQueue.EnqueueMaintenanceAsync`): a queued maintenance merges the request. It takes the
  union of `DeletePoints` and keeps `ConvertToPacks` if either asks for it.
- **Timing:** maintenance still waits until no backup runs. The points leave the lists at once, because they are
  marked Deleting.
- **Scope:** SQL Server backups (`SqlBackups`) of an existing job follow its SQL retention and are not deleted by this.
  Those no job keeps any more (without a job, or of a removed copy job) are deleted with the restore points
  (`MaintenanceRequest.DeleteSqlBackups`, added 2026-12-15 on the user's choice after the live check).

### C. Console
- **Routing:** new page `Pages/RepositoryDetail.razor` on `/infrastructure/repositories/{Id:guid}`.
  - For a scale-out repository it renders the current `ScaleOut.razor`, which becomes a component without `@page`,
    with a new first tab **Contents**.
  - For an extent id it navigates to its scale-out repository.
  - Otherwise it renders the simple layout:
    - **Header:** name, kind, back to Repositories, **Backups** (link to `/backups?repo=`), **Remove unreferenced data
      now** (`POST /gc`, Administrator) and **Import restore points missing in the catalog** (`POST /rescan`,
      Operator).
    - **Tiles:** Space (`CapacityBar`), Restore points (objects), ≈ Stored, Data reduction, Last maintenance (link to
      the session).
    - **Facts:** path or bucket, held by (server or proxy), encryption (fingerprint), storage format and pack size,
      block size, compression, tasks, object lock (S3).
    - **Contents:** the new component (below).
- **New component `Components/RepositoryContents.razor`**, used by both layouts:
  - collapsible groups, each with its object rows;
  - columns Objects, Restore points (+ SQL), ≈ Stored, Share (bar plus percent of the repository's ≈ stored), Oldest–newest;
  - a menu per group and per object: **Show in Backups** (`/backups?repo=&job=`, with `job=0000…` for "Without job" and
    `q=<name>` for an object) and **Delete from disk…** (Administrator; for others disabled, with
    `Auth.Needs`).
- **Delete panel:** inline, like Rebalance.
  - It shows the preview: N points, ≈ size, the skipped points with reasons, and a note that space returns after the
    maintenance run.
  - Buttons Cancel and **Delete N restore point(s)** (red).
  - A snackbar then links to the session. The contents reload.
- **Repository list:** the name links to the detail page for every kind (today only scale-out). The row menu gets
  **Open** for every kind; "Backups in this repository" stays.
- **Hints and terms** follow `console/help-and-hints`. The empty state reads "No restore points in this repository
  yet."

### D. Manual (en + de)
- `repositories.md`:
  - "What the page shows": the name opens the repository.
  - New sections **Open a repository** (`#open-a-repository`) and **Delete backups from a repository**
    (`#delete-backups-from-a-repository`).
- `scale-out.md`: the Contents tab.
- `restore-points` / backups page: a pointer for deleting more than one point.
- The German mirror follows the rules (translated-from hash, `{#id}`, "Sie", English labels in bold, ≤120 characters).

## Tasks
1. **Save spec documentation.** Create `agent-os/specs/2026-12-15-1848-repository-detail-page/` with plan.md,
   shape.md, standards.md (the two standards in full) and references.md. Add a roadmap entry "in progress".
2. **Contents API:** contracts DTOs, `RepositoryContents`, endpoint and role entry. Integration tests:
   - job, copy and "Without job" groups;
   - scale-out across extents;
   - an extent id;
   - SQL backups counted;
   - totals and reduction.
3. **Delete backups (server):**
   - `RestorePointDeletion` refactor, with the single DELETE unchanged in behaviour;
   - `MaintenanceRequest.DeletePoints`, runner, queue merge, preview and start endpoints, role entries.
   - Tests:
     - preview counts and skip reasons (immutable, IR use);
     - start → points Deleting plus one session per extent;
     - the runner deletes them, then one GC;
     - a queued session merges;
     - 409 on a changed count;
     - 403 for Operator;
     - the single delete still passes its tests.
4. **Console:**
   - `RepositoryDetail.razor`, `RepositoryContents.razor`, ScaleOut as a component with the Contents tab;
   - list links and menu.
   - bUnit tests: tiles and facts; groups and links; the delete panel (preview → start); ReadOnly without delete;
     extent redirect; the scale-out tab.
5. **Manual en+de**, roadmap.
6. **Wrap-up:**
   - full suite, forbidden-word scan, commit, push to main, CI incl. Windows, deploy when idle;
   - live check on the deployed test instance, using only data I created or that the user approved: open two
     repositories, read the contents and check the numbers against `/backups?repo=`. Run a delete only on a test job's points made for
     it;
   - memory and roadmap "done".

## References
- `src/Backdafuckup.Web/Pages/ScaleOut.razor`: page layout, tabs, the Rebalance inline panel.
- `src/Backdafuckup.Web/Pages/Backups.razor` `BuildGroups()`: job, copy and "Without job" grouping; query names `repo`,
  `job`, `q`.
- `src/Backdafuckup.Web/Pages/Repositories.razor`: tables, the `Actions` menu, `Points`/`BackupsOf` (96ac801).
- `src/Backdafuckup.Server/ScaleOut/ScaleOutChains.cs`: SQL aggregation of points and SQL backups per job and object.
- `src/Backdafuckup.Server/Api/BackupVms.cs`: grouping and `RepositoryGroups.LogicalAsync`.
- `src/Backdafuckup.Server/Api/OperationEndpoints.cs:833`: the single DELETE (checks, mark, tokens, maintenance).
- `src/Backdafuckup.Server/Engine/RestoreSessionRunner.cs:716`: `MaintenanceRequest`, `MaintenanceSessionRunner`.
- `src/Backdafuckup.Server/Engine/SessionQueue.cs:266`: `EnqueueMaintenanceAsync` (queued merge).
- `src/Backdafuckup.Server/Engine/CatalogDeletes.cs`: mark and unmark.
- `src/Backdafuckup.Server/Security/EndpointRoles.cs`: role per endpoint (the single delete is Administer).

## Verification
- `scripts/test.sh` per project; Server integration tests for A and B; bUnit tests for C; manual tests (22).
- Then the full suite in `$S/wt-suite`, then CI green on Linux, Windows and integration.
- **Live on the deployed test instance:** the detail page for a directory repository, an S3 repository and a
  scale-out repository. The tiles and groups must
  match `/backups?repo=`.
- **A delete run** uses only on points of a throwaway job made for the test. Check:
  - the preview;
  - one maintenance session with the per-point log;
  - the points gone;
  - the space freed.
