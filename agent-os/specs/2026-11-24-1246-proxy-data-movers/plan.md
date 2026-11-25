# Proxy Data Movers — Plan

## Context

Every byte of backup data passes the backup server today. Proxies only serve source disks (NBD over WebSocket tunnels
for HotAdd and array snapshot LUNs; LVHD/VMFS are parsed on the server). The pipeline (chunk, hash, dedupe, compress)
runs in the server, and a repository is a directory on the server: `LocalDirectoryRepository`, held by one process
through `.owner.lock`, with GC protection, pins and the pack index in that process's memory. The user runs Veeam with
physical proxies P1 and P2 (two physical proxies) that reach the Alletra (sources, SAN snapshots) and the HPE MSA (repository storage)
over iSCSI or FC, so data moves from source to repository on the proxy. The user wants the same. A Synology iSCSI target
(a test volume on a Synology NAS) is there to build and test with on a non-production proxy.

## Decisions (user, 2026-11-24)

- **One proxy kind** with capabilities (HotAdd, NBD, SAN, Tape, new: repository host); a proxy does what its machine reaches.
- **Per job:** proxies *automatic* (default) or a fixed list, as in Veeam. Automatic prefers **direct** (one proxy reads
  the source and holds the target repository, e.g. P1: Alletra snapshot in, MSA LUN out), then **proxy to proxy** (the
  reading proxy hashes and compresses, the repository's proxy takes only missing chunks), then **through the server**
  (sources only the server reaches, e.g. XCP-ng NBD today).
- **LUN setup by the agent** from the console after confirmation: iSCSI login (persistent), GPT, format (Windows ReFS
  64K, NTFS 64K before Server 2019; Linux XFS), mount. FC LUNs are presented by the admin; the agent formats and mounts.
- **Port on repository proxies** for proxy-to-proxy data: 9556/tcp, TLS with the proxy's key pinned by the server,
  one-time token per connection, open only while the proxy holds a repository.
- **First repository:** the Synology target on a Linux test proxy; then P1/P2 with MSA LUNs (Windows; every
  step there asked first). P1 and P2 each get their own LUN (a ReFS/NTFS LUN is mounted by one server); later one
  scale-out repository over both.
- **Stage 1:** backup, full VM restore, verify, GC on proxy repositories. **Later:** instant recovery served from the
  repository's proxy, file/SQL/AD restores, tape written on the proxy (MSL6480 on P1), scale-out extents on proxies,
  copies between repositories, P2.
- **Roadmap:** next in phase 2, before SMB/NFS/S3. **Visuals:** none. **References:** computer backup "hash first",
  proxy tape channel, `prepare-san`, scale-out moves (approved).

## Design

**A. Repository host role.** `BackupRepositoryEntity.HostProxyId` (null: the server); path uniqueness is (host, path).
Only the proxy agent ever opens the repository (owner lock, GC protection, writers, pins, plans all stay on the proxy,
keyed by channel session and handle). The server uses `RemoteRepository` (implements the repository interfaces), which
talks to the agent over a **repository protocol**: binary over `WebSocketStream` like the NBD tunnels (pooled buffers,
header = request id/op/length, one control lane plus 4–8 data lanes, credit-based flow control for streams, no RPC
timeout for GC/verify/convert: cancellable with progress frames). Capability flag `repository-v1`; the proxy protocol
version stays (a bump would strand agents). Losing the channel disposes the proxy's writers (uncommitted restore points
deleted) and drops pins; nothing re-attaches.

**B. Core seams first.** Async and batch members instead of sync calls over the wire (`PinAsync`, `BeginWriteAsync`,
`TryReuseChunksAsync`, `PlanReadAsync` returning a summary + handle the proxy re-plans locally, cached storage stats,
`TryGetManifestAsync(id)`); `IRepositoryMaintenance` (pack upgrade, loose packing, format/pack stats, repack options)
replacing the casts to `LocalDirectoryRepository`; one host-aware service for `DriveInfo`/`Directory.Exists`/`repo.json`
checks; proxy paths in `ManifestPath` prefixed with the proxy and never used as server paths.

**C. Writes into a proxy repository.**
- **Through the server (3a)** is the remote writer itself: micro-batched "have?" checks across the pipeline's parallel
  puts (64 ids or 1–2 ms), missing chunks compressed with `ChunkCodec` and sent as stored records (the proxy decodes and
  re-hashes). Every producer through `IRepositoryWriter`/`ISqlBackupWriter` works this way (VM disks, computers, SQL
  backups, Kubernetes, imports); the prehashed sink calls `TryReuseChunksAsync` outside its lock.
- **Direct (3b):** the server keeps snapshots, CBT, guest processing and the catalog and sends `backup-disk` per disk
  (reader spec: device by WWN/serial, layer raw / LVHD chain / VMFS path, changed extents in binary, base point, disk key,
  chunk size); the agent runs `DiskBackupPipeline` against its local writer, reads the base index and writes the new
  one locally, streams progress, returns index ref and counters. No NBD tunnel is opened for such disks.
- **Proxy to proxy (3c):** the reading proxy runs the pipeline with the remote writer pointed at the repository proxy's
  port (token from the server).
- **Planner:** job setting `Proxies: automatic | list`; per VM/disk the server picks direct > proxy to proxy > server from
  capabilities (SAN host objects, HotAdd placement, repositories held, listener reachable) and logs the choice and why;
  falls back when a step fails before data is written.

**D. Consistency and lifecycle.** A transport failure during commit is "outcome unknown": the row stays `Creating`,
commit is idempotent (same id and manifest hash), and each proxy repository is reconciled when its proxy connects (also
startup leftovers that today run only once at server start). A proxy offline → its repositories offline at once (fail
fast; metrics don't hang). Self-update is refused while a hosted repository is busy; the server drains (no new sessions)
and offers it again when idle; shutdown disposes repositories (seals packs) within the stop timeout. GC time cutoffs are
only ever computed on the proxy. Deleting a proxy that hosts repositories is refused. In stage 1 instant recovery and
file-level browsing from proxy repositories are refused with a reason (synchronous chunk reads over the network; stage 2);
proxy repositories cannot be scale-out extents yet.

**E. LUN setup (safety).** Per-proxy opt-in "may prepare repository disks", off by default (stays off on P1 until
asked). Candidates: only LUNs of the target IQN the admin entered, by serial/NAA, no signature (blkid/wipefs; zero first
and last MiB), not open, not an array snapshot serial; checked again right before writing; the admin types the serial
suffix and size. The console shows every command first (as the host-object dialog does). The repository root gets a host
claim (proxy id + machine id) and must be a mount point with the expected file system UUID before open/create (an
unmounted mount point must never become a repository on the system disk). **Linux:** node record automatic, other
Synology targets' records manual, `.mount` unit with `_netdev` and ordering after iscsid, a drop-in for the proxy
service (`ReadWritePaths`, `RequiresMountsFor`) done through `systemd-run` (the unit is `ProtectSystem=strict`); the
install script keeps drop-ins; path-loss (XFS shutdown) detected and reported. **Windows:** persistent
`Connect-IscsiTarget`, service depends on MSiSCSI, the LUN set online and writable once despite SAN policy
OfflineShared, ReFS only on Server SKUs; source disks stay read-only; manifest rename with `MOVEFILE_WRITE_THROUGH`
(Windows has no fsync/syncfs path today); Synology write cache needs a UPS or a verified flush.

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-11-24-1246-proxy-data-movers/` with `plan.md` (this plan), `shape.md` (scope, the decisions above,
context: Veeam proxies P1/P2, MSA, Alletra, Synology), `standards.md` (pointer to the foundation spec's standards;
public APIs only, no purchased-product code, English docs, placeholders instead of internal names), `references.md`
(repository interfaces and callers, `DiskBackupPipeline(.Prehashed)`, `MachineProtocol`, proxy agent + tape channel,
`SanPreparation`, `ChainMover`). Roadmap entry in `agent-os/product/roadmap.md`. Commit.

### Task 2: P0 – Core seams (no behaviour change)
Async/batch interface members, `IRepositoryMaintenance`, plan summary + handle, `TryGetManifestAsync`, host-aware path
service, `HostProxyId` column + migration, prehashed sink refactor. Files: `Core/Repository/IBackupRepository.cs`,
`RepositoryTransfer.cs`, `Storage/LocalDirectoryRepository*.cs`, `DataMover/DiskBackupPipeline.Prehashed.cs`,
`Server/Engine/{EngineInfrastructure,RestoreSessionRunner,RestorePointAccess}.cs`, `Telemetry/StateMetrics.cs`,
`Api/InfrastructureEndpoints.cs`, `ScaleOut/{ChainMover,ScaleOutAdmin}.cs`, `Tape/TapeSetWriter.cs`, `Data/Entities.cs`.
Exit: all tests green; no server cast to `LocalDirectoryRepository` left except the factory and the tape cache; a
repository contract test suite passes against the local repository.

### Task 3: P1 – Repository role and remote repository (on a directory mounted on a Linux test proxy)
Repository protocol with lanes; `Proxy/ProxyRepositoryRole.cs` + dispatcher; `Server/Proxies/RemoteRepository*.cs`,
`ProxyRepositoryChannels.cs`; `ProxyAgents.cs`/`ProxyEndpoints.cs`; agent references Storage; 3a writer (incl. SQL);
verify/GC/convert on the proxy; create/import with `HostProxyId` (console: *Repositories → Add → on a proxy*); offline
handling; commit reconciliation (`BackupSessionRunner.cs`, `EngineServices.cs`); update gating and drain; refusals for
IR/browse/scale-out. Exit: contract suite over an in-memory transport incl. the GC concurrency test and fault injection;
API tests: XCP-ng full + incremental into a proxy repository, bit-identical restore, full verify, retention + GC frees
space, agent killed mid-backup → task fails with reason, no orphan, back online after reconnect, update offered when idle;
lab throughput with 4 lanes at least the server-local repository's.

### Task 4: P2 – LUN setup, Linux/XFS first, then Windows/ReFS
`Proxy/RepositoryDisks.cs` (+ `Windows/WindowsRepositoryDisks.cs`), `San.cs` (node startup), proxy unit + install script
drop-ins, opt-in flag on `ProxyEntity`, `Storage/AtomicFile.cs` write-through; console *Backup Proxies → proxy → Add
repository storage* wizard. Exit: unit tests for candidate filter and command plans; lab: Synology on a Linux test proxy end to end,
reboot → online without help, 3-minute Synology outage idle recovers and during a backup fails cleanly (`xfs_repair -n`
clean), foreign/non-blank disks refused; Windows variant on the lab Windows VM before any production proxy.

### Task 5: P3 – Direct backups on the repository's proxy (HotAdd) and proxy selection
`backup-disk` op and agent pipeline host (agent references DataMover); `BackupSessionRunner.BackupDiskAsync`,
`Core/Proxies/IProxyPool.cs` (proxy + handle of a disk), lazy NBD tunnels, `VSphereBackupSession` proxy choice preferring
the repository proxy; job setting `Proxies: automatic | list` (entity, editor, planner, log lines). Exit: direct and
through-server runs of the same VM give identical indexes; no tunnel opened for direct disks; server NIC carries almost
no disk data.

### Task 6: P4 – Direct backups from SAN snapshots and XCP-ng NBD on the proxy
Lvhd/Vmfs readers in the agent with a reader spec (`Arrays/ArrayDiskReaders.cs`, `ArraySnapshotService.cs`), XCP-ng NBD
read by the proxy (NBD details from the server), `UnchangedRegionCheck` on the proxy; fallback to the server path when
the proxy cannot reach the source. Exit: array snapshot backups land in the proxy repository and pass the checks.

### Task 7: P5 – Proxy to proxy
Listener on repository proxies (9556, TLS pinned, tokens issued by the server, open only while holding a repository),
remote writer from a reading proxy; planner uses it when direct is not possible. Exit: a VM read by one proxy lands in
another proxy's repository without passing the server; refused tokens and unreachable listener fall back with a reason.

### Task 8: Later stages (own specs or tasks)
Instant recovery and file/SQL/AD restores from the repository's proxy, tape on the proxy (local `TapeSetWriter`), scale-out
with proxy extents (P1 + P2), copies between repositories, P2 onboarding.

Each implementation task: tests green, admin guide and runbook updated, commit and deploy; steps on P1/P2 only
after asking.

## Verification
- **Contract suite** (new Repository tests): one abstract suite run against the local repository and against
  `RemoteRepository` over an in-memory duplex (pipes + `WebSocket.CreateFromStream`) to the proxy host role; port the GC
  concurrency, import-reuse-before-commit, repack and SQL GC tests. **Fault injection:** drop after N bytes, after a commit
  before its reply, during `ReadStoredAsync`.
- **Server integration** (`ApiIntegrationTests.ProxyRepository.cs`, pattern of `ApiIntegrationTests.ProxyTape.cs`):
  in-process `ProxyAgentClient` with the repository role on a temp directory, server `TimeProvider` injected; create,
  backup from the fake XCP-ng pool, restore, verify, retention + GC, disconnect mid-backup, reconnect, update offer;
  P3 with the vSphere fake and `FileBlockDevices` (no tunnel, identical indexes).
- **Agent unit tests** (Proxy.Tests): disk-preparation planner with a fake command runner (candidate filter, command
  order, mount unit and drop-in, refusals), Windows scripts, dispatcher handle lifetimes. **DataMover.Tests:** batching
  writer, reuse outside the lock.
- **Lab** (runbook section): Synology on a Linux test proxy (setup, reboot, path loss idle/busy, DSM update, power cut if possible),
  throughput by lane count, Defender exclusion on Windows; then P1/P2 with MSA LUNs and Alletra snapshots (asked first),
  throughput compared with the server path.

## As built

### P0 – core seams (2026-11-24)
- `IRepositoryMaintenance` (Core) with `RepositoryPackStats`/`PackLooseResult` moved from Storage; the server's casts to
  `LocalDirectoryRepository` are gone except the repository factory, the tape cache and the local create/import paths.
- Async/batch members as default interface methods: `PinAsync`, `PinSqlBackupAsync`, `BeginWriteAsync`,
  `BeginSqlBackupAsync`, `GetStorageStatsAsync`, `TryGetManifestAsync`, `TryReuseChunksAsync`, `PlanReadAsync`,
  `ContainsRestorePointAsync`/`ContainsSqlBackupAsync`; `ChunkReadPlan` carries `Count` and a `Handle` (summary-only plans).
  Callers in the backup runner, restore point access, tape writer and restore, SQL receiver, chain mover and metrics use them.
- The prehashed sink asks the repository in one batch per offer, outside its lock (`_checking` holds the chunks meanwhile).
- `BackupRepositoryEntity.HostProxyId` (migration `RepositoryHostProxy`); `RepositoryVolumes` probes volumes per host.
- `RepositoryContractTests` (Storage.Tests): one suite against the interfaces only.

### P1 – repository role and remote repository (2026-11-24)
- Protocol in `Backdafuckup.Storage/Remote`: `RepositoryLane` (one WebSocket; 16-byte header, JSON part, data part sent as a
  second fragment; rented receive buffers), `RepositoryCaller` (requests over lanes, streams with credits, uploads in 4 MiB
  pieces, cancel, errors carried as the host's exception kinds), `RepositoryHost` (the only owner; handles per connection,
  dropped with it), `RemoteRepository` (all repository interfaces; chunks as stored records: encoded on the server, decoded and
  hash-checked on both sides).
- Agent: `ProxyRepositoryRole` (4 lanes per session, reconnects), capability `repository-v1`, message `repositories` (on while
  the proxy holds repositories, sent after every hello), self-update refused while a repository is in use.
- Server: `ProxyRepositoryChannels` (lanes gathered per session, replaced by a newer session), lane endpoint
  `api/agent/proxies/{id}/repository`, `RepositoryManager` opens `RemoteRepository` for proxy rows (fails fast when offline),
  `POST /api/repositories` with `HostProxyId` (create or import on the proxy), close on removal, removal of a proxy holding
  repositories refused, state *Offline* while the connection is down.
- Commit outcome unknown (`IOException` from a remote commit) keeps the row *creating*; `ProxyRepositoryReconciler` completes or
  removes such rows when the proxy's connection comes up.
- Stage 1 limits (`ProxyRepositoryLimits`): browsing files, file/SQL/AD restores, publish/export and instant recovery from proxy
  repositories are refused with the reason; imports into them (`BeginImport`) and SQL reads are not supported yet; proxy
  repositories cannot be extents.
- Tests: the contract suite also over two in-memory WebSocket lanes to a `RepositoryHost`;
  `ApiIntegrationTests.ProxyRepository.cs` (create on a proxy, full + incremental from the fake pool, verify, restore, refused
  browse, delete + GC, offline with reason).
- Follow-ups (`64aa01d`, then): renewing a proxy's install ends its tape and repository connections too; removing a proxy's
  last repository sends `repositories` off; an update the agent refused (disks open, repository in use) is offered again
  every 5 minutes (`ProxyAgents.UpdateRetryInterval`) while connected. No drain: sessions are not held back for an update.
- Lab (runbook PR1–PR3, 2026-11-24): passed on the Linux test proxy.
- Not yet: micro-batching of reuse checks across parallel puts (one round trip per changed chunk now), fault-injection tests,
  lab throughput (runbook PR1–PR3). (All three done since: `ReuseBatcher`, `RemoteFaultTests` — the commit's answer lost,
  the connection broken mid-backup and mid-stream —, PR15.)

### P2 – repository disks, Linux (2026-11-24)
- `Proxy/RepositoryDisks.cs`: `IRepositoryDisks`, `LinuxRepositoryDisks` (scan of the admin's target: discovery `-o new` and
  login without touching `node.startup`; LUNs by `iscsiadm -m session -P 3`; blank = serial known, no partitions, no
  holders, not mounted, `blkid -p` finds nothing, first and last MiB zero), preparation (node.startup automatic for that
  target, enable open-iscsi/iscsi, parted GPT, `mkfs.xfs -K -L name`, mount point `chattr +i`, mount unit by UUID with
  `_netdev,nofail`, drop-in `ReadWritePaths=-…` + ordering for the agent's service, enable --now, check, registry
  `/etc/backdafuckup-proxy/repository-disks.json`), dry run listing every command and file, path check for the
  repository host (a repository on a disk opens only while that file system is mounted there).
- Agent: `prepare-repository-disk` command run through `systemd-run` (outside the sandbox), restart afterwards; messages
  `disk-list`/`disk-scan`/`disk-prepare`, capability `repository-disks-v1`, disks in the hello; refused while disks are
  open or a repository is in use.
- Server: `ProxyEntity.RepositoryDisksEnabled` (migration `ProxyRepositoryDisks`), `PUT/GET /api/proxies/{id}/repository-disks`,
  `POST …/scan`, `POST …/repository-disks` (dry run, or confirmed by the serial's last 6 characters); disks on `ProxyDto`.
- Console: disk panel on *Backup Proxies* (allow, scan, choose a blank LUN, dry run, confirm); *Repositories → Add* offers
  the proxy's disks as paths.
- Lab PR4–PR7 (`e163da0`, `905beef`, `7ed5e4a`): rescan only iSCSI sessions (IDE ports block on vSphere VMs), iSCSI
  replacement timeout 600 s for the disks' targets, shut-down XFS detected and remounted by the agent (transient unit),
  drop-in names the parent `/srv/backdafuckup` (a shut-down XFS answers stat with EIO).
- Windows (`a9deaf3`): `WindowsRepositoryDisks` (portal + connect for the scan; Register-IscsiSession, online/writable,
  GPT, highest free letter, ReFS 64K or NTFS 64K, service depends on MSiSCSI, registry with the volume name);
  write-through renames (MoveFileEx) and a volume flush before commits on Windows.
- Not yet: removing a disk from the console; server state of a proxy repository tied to its disk's state.

### P3 – direct backups on the repository's proxy (2026-11-24)
- Repository protocol op `BackupDisk` (57): the server sends the disk's handle on the proxy, the changed extents and the
  base restore point; the proxy agent (`ProxyDirectDiskBackup`, `HostedDiskBackup` in DataMover) runs
  `DiskBackupPipeline` against the open device into the session's writer, writes the disk index, streams progress
  (JSON progress frames) and answers index reference, statistics and counters.
- `IProxyHostedWriter` (RemoteRepository writers, with the holding proxy), `IProxyDiskSource` + `ProxyDiskLocation`
  (vSphere HotAdd sources), `DiskReaderOptions.DirectProxyId`: on the holding proxy no tunnels are opened.
- `VmBackupRequest.PreferredProxyId`: the holding proxy is chosen first for HotAdd (if it sees the datastores); the log
  says when another proxy reads and why.
- Test: `ApiIntegrationTests.DirectBackup.cs` (fake vSphere: full + incremental on the proxy, no tunnel, content equal,
  verify).
- Job setting *Backup proxies* (`JobEntity.ProxyIds`, migration `JobProxies`, `VmBackupRequest.AllowedProxyIds`, job
  editor): automatic (empty) or a fixed list for HotAdd; SAN proxies stay automatic (array snapshots batch several jobs).
- Not yet: SAN (array snapshots) and XCP-ng NBD read on the proxy (P4); proxy to proxy (P5).

### P4 – direct backups from array snapshots and XCP-ng NBD on the proxy (2026-11-25)
- `DirectDiskRequest.Source` (`DirectDiskSource`: kind `lvhd`/`vmfs` with the LUN's handle and the `ArrayDiskFacts` the
  server checked, or `nbd` with the endpoints XAPI offers, the host key pinned) and `UnchangedCheckRegions`;
  `DirectDiskAnswer.Verification`. `IProxyDiskSource.Location` is nullable (NBD: open nowhere) and has `Direct`.
- Agent: `ProxyDirectDiskBackup` opens the VHD chain (`LvhdSnapshot` over the open LUN; `DiskReaderBlockSource` and
  `LvhdDiskReader` moved to Lvhd), the VMDK (`OpenVmfsReader`, one volume per LUN shared while its disks are backed up)
  or an NBD pool (endpoints in the server's order); refusals before anything is written are
  `DirectSourceUnavailableException` (carried across the protocol). Capability `direct-sources-v1`
  (`RepositoryHost.ReadsSources`). `UnchangedRegionCheck` moved to DataMover and runs in `HostedDiskBackup`.
- The single-file agent carries OpenVmfs's native library as a resource (`NativeLibraries`, a `DllImportResolver`): written
  to `<program dir>/native/<hash>/` on first use, older versions removed; a self-update replaces only the program file.
- Server: `DiskReaderOptions.DirectSources` (the holder has the capability and the job's proxy list includes it);
  `VmSnapshotContext.PreferredProxyId` → `ArraySnapshotService` tries the holder first for the batch and logs why not;
  the lease returns a reader that is also an `IProxyDiskSource` when the LUN is open on the holder; Xen returns the NBD
  endpoints (`NbdOnProxy`) instead of connecting. The runner falls back to reading here on
  `DirectSourceUnavailableException` (with a warning) and takes the unchanged check from the proxy's answer.
- Tests: `ApiIntegrationTests.DirectSources.cs` (XCP-ng NBD on the proxy full + incremental, fallback when the proxy reaches
  no endpoint, LUN SR from an array snapshot on the SAN proxy holding the repository with the server reading metadata only,
  the holder named when another proxy reads), `ProxyDirectDiskBackupTests` (VMFS disks sharing one volume, the unchanged
  check on the proxy, refusals).
- `DirectSourceMemory` (after PR11): a proxy that reached no NBD endpoint is not asked again for an hour per pool.
- Lab (2026-11-25): PR10 (NBD on the Linux test proxy, 106 MB/s, verify clean) and PR11 (fallback) passed; `vmfs-check`
  loads the embedded native library on the Linux and the Windows lab proxy.
- Not yet: PR12 (array snapshots on a SAN proxy that holds a repository: a production proxy, asked first).

### P5 – proxy to proxy (2026-11-25)
- Repository protocol: `GrantWriter` (58) on the repository's host lends the server's writer with a one-time token (good
  for one connection within 5 minutes, revoked with the writer); a connection made with it holds the writer as handle 1
  and may only open (description only), reuse/put chunks, write disk indexes into it and open the base restore point
  (`RepositoryHost.Claim`, `ServeGrantedAsync`, the session's lent mode). `AttachWriter` (59) on the reading proxy connects
  to the data port and holds the writer (`RemoteRepository.AttachWriter`); `BackupDisk` on that handle writes there.
- Data port (`Proxy/ProxyDataPort.cs`): TCP 9556 (`BDFU_PROXY_DATA_PORT`), TLS with a self-signed ECDSA key made at each
  agent start (pinned by the server from the agent's answer to `repositories`), a preamble per lane
  (`Storage/Remote/ProxyDataPreamble.cs`: connection, lane, token; the host answers accepted or why not), then the lane's
  WebSocket frames over the TLS stream (no HTTP); 4 lanes per connection. Open only while the proxy holds repositories
  (`repositories` with `Listen`); Windows adds the firewall rule `backdafuckup-proxy-data` (program-bound) itself.
- Capability `proxy-to-proxy-v1` (the agent attaches and can open a data port).
- Server: `ProxyMovers` (refusal, attach: grant from the holder's writer, the reading proxy's repository connection turned
  on for it via `ProxyAgents.MoverConnectionAsync`), `ProxyAgents.DataPort` (addresses from the hello, port and key from
  the reply). Runner: a disk open on another proxy than the holder goes proxy to proxy (one attach per reading proxy and
  VM, released after the disks, before the commit); `DirectSourceUnavailableException` (unreachable port, refused token)
  falls back to the server with a warning and is remembered for an hour per pair (`DirectSourceMemory`). The array lease
  hands out the LUN's source description for the SAN proxy when the repository is on another proxy.
- `RepositoryHost.Busy` also counts running disk backups (an agent update waits for them).
- Tests: `LentWriterTests` (lending, limits, single use, revocation), `ProxyDataPortTests` (TLS on loopback: lanes with
  the pinned key and token; another key, a spent token, a closed port refused with the reason),
  `ApiIntegrationTests.ProxyToProxy.cs` (vSphere HotAdd on one proxy into another's repository: full, incremental,
  verify; unreachable port: fallback and memory).
- Lab (2026-11-25): PR13 (HotAdd on the Linux test proxy into the Windows lab proxy's repository; active full 383 MB/s,
  verify clean) and PR14 (blocked data port: fallback and memory) passed.
- Imports into repositories on proxies (2026-11-25): `BeginImport`/`BeginSqlImport` (80/81) with the original manifest,
  reuse and stored records through `TryReuse`/`PutEncoded` on the import's handle, `ImportWriteFile` (82), `ImportCommit`
  (83) with the manifest adjusted on the caller's side (an adjustment cannot travel), the host setting the new ids again;
  contract test for local and remote (uncommitted leaves nothing, reuse kept through GC).
- Restores from repositories on proxies (2026-11-25): the stage-1 limits are gone (`ProxyRepositoryLimits` removed):
  browsing and restoring files, SQL Server restores/publish/export, AD explores and instant recovery read through the
  server (`RemoteChunkReader`, sync reads for the file system parsers); SQL backups are read remotely (`OpenSqlBackup` 63
  with the manifest, `SqlReadFile` 64 with a file's index, the file checked on the caller's side). Tests: SQL contract
  test, file browsing and instant recovery (XCP-ng) from a proxy repository. Serving them from the proxy itself (NFS,
  file browsing there) stays a later optimisation.
- Scale-out extents on proxies (2026-11-25): `AddExtentDto.HostProxyId`; the agent creates or finds the extent's
  repository (`RepoOp.Create`, as for a repository on a proxy). `ExtentSpace` gives placement, moves and the balancer an
  extent's room: on the server through its drive, on a proxy as it reports (cached stats; the balancer refreshes them
  every minute); offline while the proxy is not connected or its repository disk has a problem. The same-volume check
  uses the proxy's repository disk (else its drive or root). Maintenance is checked before the proxy branch when a
  repository is opened. Moves need nothing new: imports into a proxy repository and reads from it already work through
  the server. Console: *On* in both add-extent dialogs, the proxy's name on the extents. Tests: extent on a proxy
  (placement, same-volume refusal, moves both ways, offline), a proxy repository converted into a scale-out.
- Tape on the proxy (2026-11-25): when the restore point's repository and the job's drive are on the same proxy,
  `TapeSetWriter` has the proxy write each archive file (`RepoOp.WriteTapeArchive` 90, `IHostedTapeArchives`,
  `ProxyTapeArchives`): the agent registers the devices its tape channel opens for the server (`LocalTapeDevices`, the
  `Opened` reply's `LocalId`), the repository host reads the chunks locally and writes them through its own `TapeDrive`
  on that device, with the header and software key from the server; it answers the file summary and the chunk location
  table (or "tape full"), and the server records the file, follows the drive's position and does the rest as before.
  Test: a proxy with repository and fake library, encrypted set over several tapes, import back byte for byte.
- Proxy switch "only when named" (2026-11-25): automatic selection (HotAdd, NBD readers and movers, SAN proxy) leaves
  such a proxy out; jobs naming it still use it; a shared storage snapshot may use it when one of its jobs names it.
- Repository disks (2026-11-25): the server polls `disk-list` every minute, a proxy repository on a disk with a problem
  is *Offline* with the reason (`ProxyAgents.RepositoryDiskProblem`), gauge `bdfu_proxy_repository_disk_up`, alert
  `BackdafuckupRepositoryDiskDown`; removal (`disk-remove`, `POST …/repository-disks/{name}/remove`, dry run, name to
  confirm, refused while a repository lies on it). Lab PR16/PR17.
- Follow-ups (2026-11-25): `ReuseBatcher` in the remote writer (the parallel puts' "have?" questions share round trips:
  one in flight plus one, the rest wait and go together, up to 256; no timer, a 1 ms wait takes 15 ms on Windows); NBD
  read by another proxy for a holder that cannot (`NbdOnProxiesAsync`: the holder, then each connected proxy with both
  capabilities and allowed by the job, each failure remembered for an hour per pool or pair); the HotAdd reader opens its
  tunnel only when the server reads (`IProxyDiskSource.OpenHereAsync`).
