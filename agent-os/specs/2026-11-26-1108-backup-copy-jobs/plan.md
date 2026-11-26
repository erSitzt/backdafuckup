# Plan: Backup copy jobs and GFS retention

## Context

Restore points live in exactly one repository today. The only second copy is tape. The roadmap lists "offsite /
immutable copy", and the proxy data movers spec (2026-11-24-1246) left "copies between repositories" open. The user wants
backup copy jobs both for a second copy in-house (another repository on other storage, e.g. a server directory → a NAS LUN on a Linux proxy,
later between the MSA LUNs of the two production proxies) and offsite: to a proxy at another site of their own network (it dials out to the server, no
inbound port there). Smaller environments will use an internet provider as a second fire compartment; S3 is the
standard for that and gets its own spec right after this one. Copy jobs must then work against S3 unchanged.

## Decisions (user, 2026-11-26)

- **Source:** the restore points (VMs, computers, Kubernetes) and SQL Server backups of selected backup jobs, like tape jobs.
- **When:** per copy job, either *immediate* (as soon as new points exist, coalesced, plus catch-up) or *scheduled* (daily/weekly).
- **WAN:** a bandwidth limit (MB/s) per job, an optional time window, cheap resume after an interruption.
- **Retention:** the copy job has its own count per object plus GFS: the newest point of each calendar week (Monday start), month and year in the job's time zone, with counts W/M/Y.
  - GFS comes for **backup jobs too**, in this spec.
- **Data path:** automatic, like backups.
  - Both repositories on one proxy: the copy runs on that proxy.
  - The repositories on two proxies: proxy to proxy over port 9556.
  - Otherwise: through the server. This path is built first.
- **Later, in their own specs:** encryption and immutability at the target (until then, TLS in transit), then S3 repositories.
- **UI:** simple, like tape jobs. RBAC like tape jobs (global roles).
- **References:** the tape jobs, the scale-out chain moves, the tape restore. No visuals.

## Design

**Catalog identity.** A copy is a new restore point (new id) in the target repository.
- `RestorePointEntity` and `SqlBackupEntity` get `CopyJobId` and `CopiedFromId` (no foreign key).
- In a copy row:
  - `JobId` stays **null**, so everything that means "backup job" ignores copies without a change: source retention, base selection, the tape job's selection, SQL retention and placement estimates.
  - `JobName` is the copy job's name.
  - `VmNativeId`, `PlatformId`, `ConnectionId` and `ObjectKind` come from the source, so scoped roles and every restore kind work on copies.
- **Manifest adjustment:** one Core function `CopyManifests.ForCopy`. It sets `Job` and `BaseRestorePointId` to null, also those of the file trees, and removes every disk's change token. Copy retention therefore never releases the source's CBT tokens. It adds an optional `Copy` record, so a repository re-import knows the row is a copy.
- **Crash safety:** a `Creating` row goes in before the import, as with backups, and the existing startup recovery handles it. SQL objects get a ledger row (`Copying`) first.
- **SQL backup sets:** today the uuid index is unique and copies get no set rows. It becomes unique per (uuid, copy job). Point-in-time restore picks the original while it exists, otherwise a copy. Copied logs therefore keep working after the source deleted the originals.
- **Lists:** `BackupVms` groups by `JobId ?? CopyJobId`, so the job's gauges and the "no job" bucket stay right. Restore points get a filter and a "copy" pill next to "on tape".

**Selection (`Copy/CopySelection.cs`).** A ledger table `copy_job_items` holds, per source object:
- state: Copying, Copied, Interrupted, Skipped, Failed;
- the target id, attempts, bytes and error.

What counts as a candidate:
- Restore points: Available points of the source jobs (in any of their repositories, not the target's) that are not copies, not tape imports, and not Copied or Skipped yet.
- Before copying, the shared retention planner runs over the job's existing copies plus the candidates. Only points it would keep get copied; the rest are Skipped. A first run does not copy 14 points to delete 10 of them.
- SQL backups: those inside the per-VM retention window, plus the newest full before it. This rule is shared with SQL retention as `SqlRetentionWindow`.

How a run proceeds:
- Order: oldest first, so each point mostly reuses its predecessor's chunks.
- A source deleted before it was copied: a warning that names the source retention, then Skipped.
- Scale-out target: the extent of the job's newest copy of that object, otherwise `ForImportAsync`.
- Checked at save time and again at run time: the target is not a source job's repository, and the chunk size matches.

**Triggers, window, bandwidth, resume.**
- **Session kind:** new `SessionKind.Copy`, with its own `SessionEntity.CopyJobId`. `JobId` stays the backup job's.
- **Triggers:** the end of a Backup session of a source job, whatever its result, and a SqlBackup run that committed objects. A trigger only stamps `TriggeredUtc`.
- **Starting runs:** `JobScheduler` queues a run when:
  - immediate jobs: the window is open, no run is queued or running, and at least 5 min passed since the last run ended; this absorbs bursts of SQL log backups;
  - catch-up: hourly and at server start;
  - scheduled jobs: on their schedule (`NextRunUtc` and misfire grace, like tape jobs), and also at the next window opening while a paused copy is left.
- **Parallel runs:** at most one queued and one running run per job. At most 2 copy sessions at once overall. They do not block maintenance.
- **Window:** `ScaleOutWindow`/`ScaleOutWindows` (`ScaleOut/RebalancePlanner.cs`) move to the Engine as `TimeWindow`.
  - At the window's end the copy stops at the next chunk and the object becomes Interrupted.
  - The session ends Succeeded with "paused at window end, N objects / X GB left, continues at …".
- **Bandwidth:** `ChainMover.Throttle` moves to Core as `TransferThrottle`, one per session. Every data path uses it, also on the proxies.
- **Resume:**
  - An aborted import seals its packs. Their chunks are found again on the next try, but the next GC of the target deletes them, since no manifest refers to them.
  - So automatic GC of a target with Interrupted items younger than 3 days is postponed, and the log names the copy job and the bytes kept.
  - A GC started by the admin still runs, with a warning.

**GFS retention (`Engine/Retention/RetentionPlanner.cs`, a pure function), shared by backup and copy jobs.**

How a policy is stored:
- A policy is `RetentionPolicy(Points, Weekly, Monthly, Yearly)`.
- `BackupJob` gets `RetentionWeekly/Monthly/Yearly`, with default 0. Existing jobs then behave as today.

Which points are kept:
- The newest `max(1, N)` points.
- Then the newest point of each of the W most recent ISO weeks that have one, then M months, then Y years. The current period counts.
- Periods are computed in the job's time zone (`ScheduleCalculator.FindZone`), per object key (`ObjectKind`, and the `PlatformId` scope for namespaces, `VmNativeId`).
- Each kept point carries a reason, shown in the log and as an optional pill.

What else applies:
- **Deletion:** extracted from `BackupSessionRunner.ApplyRetentionAsync` into `RestorePointRetention.ApplyAsync`.
  - Unchanged: skips running instant recoveries, `CatalogDeletes` mark and unmark, pinned points deleted later, one maintenance run per repository.
  - Change tokens are released only for backup jobs. Only the newest point holds tokens today anyway (`ReleaseBaseTokensAsync`).
- **SQL window:** starts at the oldest point of the newest-N window, not at the oldest restore point. Otherwise GFS would keep logs for years. A GFS point keeps the SQL snapshot fulls inside it. Without GFS nothing changes.

**Data paths (`Copy/CopyPaths.cs`, per object, each choice logged with its reason).**
- **Copy core: `Core/Repository/RepositoryCopier.cs`.** It generalises `ChainMover.CopyPointAsync` and `CopySqlBackupAsync`:
  - target id and adjustment, throttle, progress, cancellation at chunk boundaries, up to 8 puts in flight;
  - the stored compressed records are copied as they are and hash-checked on write.
  - `ChainMover` is rebuilt on top of it, keeping ids and passing no adjustment.
  - It uses only `IRepositoryTransfer`, `IChunkLocator` and verify, so S3 fits later.
  - New `TryReuseChunksAsync` on the import interfaces, batched over the wire in `RemoteImport`. Today it is one round trip per chunk, which the WAN cannot afford.
- **A, through the server:** source and target opened by the server, local or through their proxies. This is also the path to a proxy at a remote site.
- **B, on one proxy:** `RepoOp.CopyObject = 91`. `RepositoryHost` opens both repositories and runs the copier locally, with progress frames and the limit. Capability `copy-local`.
- **C, proxy to proxy:**
  - Grants also for import handles, and new lent operations: TryReuse, PutEncoded, ImportWriteFile; never commit.
  - `RepoOp.PushToAttached = 92`: the source proxy attaches to the target's port 9556 and pushes its stored chunks.
  - The server commits the adjusted manifest and verifies. Capability `copy-push`.
  - If attaching fails: a warning, the pair is remembered for 1 h, and the same object goes through the server; chunks already sent are reused.
- **Verify:** `Quick` on the target's host after each object, so no WAN traffic. On failure the copy is deleted and the item marked Failed; after 3 failures it is Skipped with a warning.

**Concurrency.**
- The source object is pinned while it is copied: source retention deletes it later, and a scale-out move leaves it.
- Imports are GC-safe (protected sets, late marks).
- Copy retention runs at the end of every session, also a paused one.

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-11-26-1108-backup-copy-jobs/` with:
- `plan.md` (this plan);
- `shape.md` (scope, decisions, context: in-house + WAN, S3 next, GFS for both job kinds, encryption/immutability later);
- `standards.md` (the foundation and proxy-spec conventions, plus: copies never touch the source's tokens or rows; a copy is only Available after verify);
- `references.md` (tape jobs, `ChainMover`, `TapeRestoreRunner`, `ProxyTapeArchives`, `ScaleOutWindows`, `RetentionPolicy` sites).

Roadmap: the "Offsite / immutable copy" entry is split into copy jobs (this spec), then S3, then encryption/immutability. Commit.

### Task 2: P1 – GFS retention for backup jobs
- `RetentionPlanner`, `RestorePointRetention` and the SQL window change.
- Migration `JobGfsRetention`.
- `JobDto`/`SaveJobDto`, validation, three fields in `JobEditor.razor` plus its review lines, admin guide.

Exit: planner unit tests (daylight-saving changes, ISO week 53, year boundary, 0 counts); engine test that a job with W=2 keeps the right points; SQL logs follow the count window. Deploy.

### Task 3: P2 – Copy jobs through the server
- **Data and contracts:**
  - Migration `CopyJobs`: `copy_jobs`, `copy_job_items`, the copy columns on restore points, SQL backups and sets, the SQL set index change, `SessionEntity.CopyJobId`.
  - `CopyJobEntity`: name, enabled, source jobs, target repository, mode, SQL, schedule, window, MB/s, retention + GFS, last and next run, `TriggeredUtc`, `ResumePending`.
  - `Contracts/CopyJobs.cs`.
- **API:** `Api/CopyJobEndpoints.cs` (CRUD, run, pending) with `EndpointRoles` like tape jobs.
- **Copy logic:** `Copy/{CopyJobService, CopySelection, CopySessionRunner, CopyCatalog, CopyTriggers}`, `RepositoryCopier` in Core (`ChainMover` on top), batched import reuse.
- **Engine wiring:**
  - `SessionQueue`, `EngineServices`: capacity, dispatch, hooks, startup reconcile of the ledger.
  - `JobScheduler`: triggers, catch-up, window.
  - GC hold in the maintenance runner.
  - `SqlRestoreSessionRunner.UsableSetsAsync` with copies as fallback.
  - `BackupVms` grouping.
- **Console and metrics:**
  - Console: a "Copy jobs" section in `Jobs.razor`, `CopyJobForm.razor` (modelled on the tape job form), the "Backup copy" session label and filter, restore point pills and filter.
  - Home timeline lane and planned runs, plus an attention item when copies lag.
  - Metrics: session kind "copy", `bdfu_copy_bytes_total{copy_job,path}`, `bdfu_copy_pending_objects`, `bdfu_copy_lag_seconds`, and an alert rule for lag.
- Admin guide.

Exit:
- Engine and API tests: backup → trigger → copy → restore from the copy (VM, files, instant recovery, SQL point in time after the originals were deleted, Kubernetes).
- Tape jobs and source retention ignore copies.
- Window pause and resume with reuse; coalesced triggers.
- Validation (same repository, chunk size), 409 when queued, roles.
- Startup recovery of Creating rows and Copying items.

Deploy. Then the lab: a server repository → the NAS repository on the Linux test proxy, with a limit and a window.

### Task 4: P3 – Copy on one proxy
`CopyObject` op, `copy-local` capability, `CopyPaths`.

Exit: API test with the in-process proxy agent, where the server's network counters stay near zero. Lab: the NAS repository → a second repository on the same test proxy. Deploy.

### Task 5: P4 – Proxy to proxy
Import grants, lent operations, `PushToAttached`, the failure cache.

Exit:
- API test: the path is chosen and logged.
- A blocked port falls back to the server, with the 1 h memory.

Lab: the Linux test proxy → the Windows test proxy, throughput compared with the server path. Deploy.

### Side fix (found while shaping)
Tape sessions never set `SessionEntity.JobId`, but the home timeline and `ScheduleOutlook.EstimatesAsync` read it. Past tape runs and tape estimates probably never show. Check this first, then fix it the same way as `CopyJobId` (its own column), with a test.

Each task: tests green, admin guide and runbook rows, commit and deploy on the test installation (check running sessions first). Nothing on the production proxies.

## Verification

- **Unit tests:**
  - `RetentionPlannerTests`, `CopySelectionTests` (namespaces with the same name in two clusters, retention filter, ledger states), `TimeWindow` across midnight.
  - `RepositoryCopierTests`: new id and adjustment, reuse after an aborted import, throttle on a fake clock, cancellation commits nothing.
  - Batched reuse with fewer round trips (in the style of `RemoteFaultTests`).
- **Integration tests:**
  - `EngineIntegrationTests.Copy`; `ApiIntegrationTests.CopyJobs`; `ApiIntegrationTests.ProxyCopy` (P3/P4).
  - Web tests for the Jobs section and the pills.
  - Full suite green before each commit.
- **Lab, on the test installation, test objects only:**
  - A copy job from a lab backup job, server repository → the NAS repository on the Linux test proxy: immediate mode, then a window with a 10 MB/s limit (pause and resume visible in the log), then restore from the copy and a full verify.
  - P3 and P4 as above. Throughput noted per path.

## As built

### P1 – GFS for backup jobs (2026-11-26, `88e8e22`)
- `RetentionPlanner` (pure: newest N, then the newest point of each of the W/M/Y most recent ISO weeks, months and years
  that have one, in the schedule's time zone) and `RestorePointRetention` (deletion shared by backup and copy jobs).
- `BackupJob.RetentionWeekly/Monthly/Yearly` (default 0), job editor *Keep longer*. The SQL window starts at the oldest of
  the newest N points (`RetentionPlanner.CountWindowStart`).

### Copy core (2026-11-26, `dba7b5f`)
- `Core/Repository/RepositoryCopier` (restore points and SQL backups; target id, adjustment, throttle, up to 4 puts in
  flight, quick verify, identical copy found again); `TransferThrottle`; `ChainMover` uses both.
- `TryReuseChunksAsync` on the import interfaces, batched by `RemoteImport`/`RemoteSqlImport` (4096 ids per round trip).
- Found and fixed: a cancelled call over a proxy's repository connection aborted the WebSocket (and every other
  request on it); a lane now always sends a started frame whole.

### P2 – copy jobs through the server (2026-11-26, `fbed0a9`, `9d3cc99`)
- `copy_jobs`, `copy_job_items`; `CopyJobId`/`CopiedFromId` on restore points and SQL backups; `SessionEntity.CopyJobId`;
  `SessionKind.Copy`. Manifest `Copy` record, `CopyManifests.ForCopy` (no job, no bases, no change tokens).
- `CopySelection` (retention filter before copying; SQL by `SqlRetentionWindow`), `CopySessionRunner` (window token,
  pause and resume, attempts, snapshot fulls of copies into the SQL catalog), `CopyTriggers` (backup and SQL runs stamp
  `TriggeredUtc`; the scheduler starts, coalesces, catches up, resumes in the window), `CopyJobService`, endpoints.
- GC hold: automatic maintenance of a repository with interrupted copies into it waits (`Engine:CopyResumeHold`); the
  copy run queues it when they are done.
- SQL backup sets unique per original and per copy job; restores and downloads prefer the original.
- Console: *Copy jobs* on the Jobs page, `CopyJobEditor`, copy blocks and pills on *Backups & Restore*, session kind
  *Backup copy*. Home timeline lane and planned runs; metrics `bdfu_copy_bytes_total`, `bdfu_copy_pending_restore_points`,
  `bdfu_copy_lag_seconds`; alerts *BackdafuckupCopyLagging*, *BackdafuckupCopyJobFailed*.
- Side fix: tape sessions record their tape job (`SessionEntity.JobId`), so tape runs and estimates show on the home
  timeline; duration estimates of tape runs no longer skipped for their parameters.
- Lab (runbook CJ1–CJ3): passed; 32 MB/s through the server into the NAS repository on the Linux test proxy.

### P3 – copy on one proxy (2026-11-26, `05d6ae0`)
- `RepoOp.CopyObject = 91`: the host runs `RepositoryCopier` between two of its repositories (limit, progress frames
  "planned N"/"sent N", quick verify there); the adjustment travels as data (`CopyMark`). Capability `copy-local-v1`.
- `Copy/CopyPaths` chooses per pair of repositories (proxy when one connected proxy with the capability holds both,
  else the server) and logs the reason once per pair; metrics `path` label `server`/`proxy`. `ChainMover` uses it too,
  so moves between two extents of one proxy run there.
- Found while testing: a stopped copy left the host's import open for a moment, and the next run found "a writer is
  already active". `RepositoryCaller.CallToEndAsync` sends the cancel and waits (at most 1 min) for the host's answer.
- Lab (runbook CJ6): passed; 52 MB/s on the Linux test proxy (NAS LUN → its system disk), 41 KB over its connection
  to the server for 3.0 GB copied.

### P4 – proxy to proxy (2026-11-26, `e77609a`)
- The target's proxy lends a copy's import (`GrantWriter` on import handles; the lent connection may only ask for
  reuse and put chunks, never commit; the grant ends with the import). Capability `copy-push-v1`.
- `RepoOp.PushToAttached = 92` on the source's proxy: attached to the lent import through the data port
  (`AttachWriter`, as for backups), it reads the chunks the target lacks and puts them, 16 at a time, in batches of
  65,536 ids, with the limit and progress lines. The server lists and checks the chunks, writes indexes and manifest,
  commits and verifies on the target (`RepositoryCopier.ChunkPush` hook; `PutStoredAsync` shared).
- `CopyPaths`: proxy to proxy when both agents can and the target's data port is known; a failed attach or a broken
  push warns, sends what is still missing through the server, and the pair goes through the server for an hour.
  Moves between extents on two proxies use it too. Metrics label `proxy-to-proxy`.
- Lab (runbook CJ7): passed; 59 MB/s from the Linux test proxy's NAS repository to the Windows test proxy, 1.7 MB over
  the Linux proxy's connection to the server for 3.3 GB; blocked port: warning after 15 s, fallback, then remembered.

### Measured paths (lab, single runs)
- Through the server into the NAS repository on the Linux proxy: 32 MB/s (CJ3).
- On the Linux proxy, NAS repository to its system disk: 52 MB/s (CJ6).
- From the Linux proxy to the Windows proxy: 59 MB/s (CJ7).

### Open
- Nothing of this spec. Next: S3 repositories (own spec), then encryption and immutability.
