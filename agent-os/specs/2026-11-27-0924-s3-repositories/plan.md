# S3 Repositories — Plan

## Context

Copy jobs are done (spec 2026-11-26-1108). For a second fire compartment, smaller environments only have an internet
provider, and S3 is the standard there. The roadmap's next step is "S3 repositories (own spec, next): copy jobs work
against them unchanged". Encryption and immutability follow in their own spec, right after this one.

Today a repository is a directory: `LocalDirectoryRepository` (Storage) on the server, or held by a proxy through
`RepositoryHost`/`RemoteRepository`. Its write path assumes a file system:
- packs appended in place in `incoming/`, then sealed by fsync + rename;
- manifests committed by an atomic no-overwrite rename;
- an exclusive `.owner.lock`;
- random reads by position, mtimes for the GC window, `DriveInfo` for space.

S3 has none of these, so a repository on S3 needs its own write, commit, ownership and GC logic. It keeps every format
as it is: packs, index segments, BDCK records, chunk indexes, manifests.

## Decisions (user, 2026-11-27)

- **Full repository:** backup jobs, copy jobs and every restore work from it, read directly from S3. Instant recovery
  and file-level restore are slower there; the docs say so.
- **Providers:** AWS S3, self-hosted (RustFS, the community MinIO fork "SILO", Ceph RGW, TrueNAS/Synology S3) and
  EU providers (Hetzner, IONOS, Wasabi, Backblaze B2). Built against the generic S3 API; provider quirks are settings.
- **Encryption:** its own spec, right after. Until then the console warns on every S3 repository that its data lies
  at the provider unencrypted (TLS in transit only).
- **Who talks to S3:** the backup server by default; optionally a proxy that holds the S3 repository, like a directory
  on a proxy (e.g. a proxy with internet access in a DMZ). The copy paths (on one proxy, proxy to proxy) then apply.
- **Client:** AWSSDK.S3 (Apache-2.0), with path-style and "checksums only when required" as settings for other
  providers.
- **Tests and lab:**
  - Automated tests run against RustFS (`rustfs/rustfs`, 1.0) and the MinIO community fork SILO (pgsty), both in
    Testcontainers. Not upstream MinIO, which is in maintenance mode.
  - The lab uses RustFS on a lab VM.
  - A real provider follows once the user provides a bucket and key.
- **GC on S3, cheap and configurable:**
  - Fully dead packs are deleted.
  - A pack is repacked only when ≥ 50 % of it is unused (per-repository setting) and it is older than a per-repository
    minimum storage time (default 0 days, e.g. 90 for Wasabi).
- **Out of scope:** S3 extents in scale-out, archive tiers, object lock (the immutability spec), client-side encryption.

## Design

**Two layers:**
1. `IObjectStore` (public, in `Backdafuckup.Storage`): put (bytes or file, optional if-none-match), ranged get, head,
   delete, list (prefix, paged), abort stale multipart uploads.
2. `ObjectStoreRepository` (in `Backdafuckup.Storage`, so it reuses the internal formats) implements
   `IBackupRepository`, `IChunkLocator`, `IRepositoryTransfer` and `IRepositoryMaintenance` on top of it.

Implementations of `IObjectStore`:
- A file-system/in-memory fake for fast tests (no Docker), with fault injection: failed puts, a crash between upload and
  manifest.
- `S3ObjectStore` (new project `Backdafuckup.Storage.S3`, which alone references AWSSDK.S3), used by the server and the
  proxy agent.

**Bucket layout** (under `<bucket>/<prefix>/`, same names as on disk):
- `repo.json`, written once on create.
- `packs/<hh>/<guid>.pack`: complete packs, immutable.
- `index/B-*.bdpi` and `index/D-*.bdpi`: so another server opens fast. Authoritative are the pack trailers.
- `restore-points/<vm>/<ts>_<id>/{manifest.json, disk-*.idx, tree-*.idx, *.zst}` and `sql-backups/...`.
- `owner.json`: the lease.

**Local state** (server data dir, or the proxy's, under `object-stores/<repositoryId>/`), rebuildable from the bucket:
- the pack index (`PackSegment` format, registry of packs with size and LastModified);
- a spool for packs being written;
- a metadata cache: all manifests, and index files on demand with a size limit. Objects are write-once, so the cache
  is never stale except by deletion.

**Write and commit:**
- A writer appends to a spool file (local disk, `PackFormat`). At its target size (64 MiB default) the pack is sealed:
  trailer + footer, then uploaded as one object with Content-MD5 (multipart above 64 MiB), indexed, and the spool file
  deleted.
- Uploads of sealed packs run in the background, at most N per repository.
- Commit: the writer's own pack and every pack it deduplicated against (as today) are uploaded. Then indexes and blobs
  are put. The manifest put comes last, with if-none-match where the provider supports it, otherwise a HEAD before it;
  that put is the commit point.
- An aborted writer seals and uploads its pack (copy resume reuses it).
- At open, spool files are salvaged (`PackFormat.Salvage`) and uploaded, as `incoming/` is today.

**Reuse checks:** from the local pack index only (no request), with the same protected sets, late marks and stripe
locks as locally.

**Reads:**
- Read plans group a pack's records into ranged GETs (runs ≤ 16 MiB, gaps ≤ 1 MiB, as `Packs.cs`), several in
  parallel, delivered in plan order. Tape, copies and full restores use this.
- Single chunks (instant recovery, file-level restore) are a ranged GET each, behind the existing chunk caches.
- A pack that disappeared after a repack: look it up again once, as locally.

**Deletes:** the manifest goes first (the object is no longer committed), then its other objects. Leftovers of an
interrupted delete or an uncommitted write are found by listing at open and in GC, and removed.

**Ownership:** `owner.json` holds the server id, host and a heartbeat (every minute). Open refuses while another owner's
heartbeat is younger than 10 minutes, naming it; the console can take over after a typed confirmation. Conditional
writes are used where the provider supports them; otherwise the lease is written and read back. The catalog remains the
real single-owner guarantee; the lease protects against a second installation on the same bucket.

**Verify:**
- Quick: index and blob files are downloaded and checked against the manifest's SHA-256, and every pack the object needs
  is HEADed for its expected size (one request per pack, not per chunk). The copy job's verify after each copy is this.
- Full: downloads the needed ranges, decompresses and checks every chunk. The console says it downloads the data
  (egress costs).

**GC:**
- Mark: as locally, reading manifests and indexes through the cache; file-tree listings are read as chunks.
- Protected sets, late marks and the 10-minute safety window by the objects' LastModified.
- Sweep:
  - fully dead packs: DELETE;
  - repack when the dead share ≥ `RepackUnusedPercent` (S3 default 50) and the pack is older than
    `MinStorageDays`, capped per run (`RepackMaxBytesPerRun`; S3 default 64 GiB): download the live records, upload a
    new pack, index it, then delete the old one.
- Packs in the bucket that no segment knows: read their trailer (ranged GET of the tail) and index them, or mark them
  dead.
- Abort our multipart uploads older than a day.
- The `HeldForCopies` hold applies unchanged.

**Space:** S3 has no free space. An optional quota (GiB) per repository serves for placement, alerts and the capacity
bar; without it the console shows used bytes and "no limit".

**TLS:** the endpoint must be https. An unknown certificate (self-hosted) is accepted only by its pinned SPKI SHA-256,
through `AmazonS3Config.HttpClientFactory` (pattern of the other pinned clients). The error names the key to pin.

**Server integration:**
- `RepositoryKind.ObjectStore` ("S3").
- `BackupRepositoryEntity` gets an `ObjectStore` jsonb with endpoint, region, bucket, prefix, path style, checksum
  mode, pinned key, quota, `MinStorageDays`, plus a `CredentialId`.
  - New `CredentialKind.ObjectStorage`: the access key is the user name, the secret is protected.
  - `Path` shows `s3://bucket/prefix`.
- `CreateRepositoryDto.ObjectStore` (secret on create; on update, null keeps it).
- Create probes the bucket: it lists the prefix, puts and deletes a probe object, then imports an existing repository
  (`repo.json`) or creates one. It refuses a prefix with foreign content.
- `RepositoryManager.OpenAsync` (`Engine/EngineInfrastructure.cs:302`) dispatches the new kind: on the server or, with
  `HostProxyId`, a `RemoteRepository`.
- `RepositoryVolumes` skips `DriveInfo` for S3.
- Metrics and `ApiMapping` cover the new kind.
- Console:
  - The create dialog in `Repositories.razor` gets the kind *Directory | S3* and the fields, with a test button that
    runs the probe.
  - An "unencrypted at the provider" warning chip on S3 repositories.
  - The capacity bar shows used / quota.
- Scale-out refuses S3 as an extent ("S3 extents come later").
- Copy jobs, tape, restores and verify need no change: everything goes through the interfaces. `CopyPaths` treats a
  server-held S3 repository like a local one.

**On a proxy:**
- `OpenArgs`/`CreateArgs` carry the object-store settings and the secret: TLS on the repository connection, in memory
  only on the proxy.
- `RepositoryHost` opens an `ObjectStoreRepository` with a cache directory in the agent's data directory
  (`/opt/backdafuckup-proxy/object-stores` on Linux, ProgramData on Windows). No manual setup on the proxy.
- Capability `repository-s3-v1`. A proxy without it is refused when the repository is created on it.

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-11-27-0924-s3-repositories/` with:
- `plan.md`;
- `shape.md` (scope, the decisions above, context: copy jobs done, encryption next);
- `standards.md`: the foundation, pack-file, proxy, copy-job and security conventions, plus:
  - nothing is referenced before its object is put;
  - the manifest put is the commit;
  - TLS never off, unknown certificates only pinned;
  - secrets never in logs or errors;
  - we never delete objects outside our prefix, never a bucket.
- `references.md`: `LocalDirectoryRepository`, `PackStore`/`PackFormat`/`PackSegment`, `RemoteRepository`/
  `RepositoryHost`, `RepositoryCopier`, `CredentialProtector`/`Credential`, `KeycloakTestServer` (container pattern), the
  pinned-TLS clients.

Roadmap: S3 marked "in progress". Commit.

### Task 2: P1 – ObjectStoreRepository on the object-store abstraction
- `IObjectStore`, a file-system/in-memory fake, `ObjectStoreRepository` as designed (spool, seal and upload, commit,
  reuse from the local index, reads, deletes, lease, recovery, verify, GC with the S3 policy, stats).
- Exit:
  - `RepositoryContractTests` gets a third subclass on the fake.
  - Unit tests: crash between pack upload and manifest; failed put; a reader after a repack; lease refused and taken
    over; GC respects `MinStorageDays` and the 50 %; the open of an existing bucket by an empty cache rebuilds the index
    from the trailers.

### Task 3: P2 – S3 client and providers
- `Backdafuckup.Storage.S3`: `S3ObjectStore` on AWSSDK.S3 with endpoint, region, path style, checksum mode, pinned
  TLS, retries and timeouts. A `ProviderNotes` table for the docs (AWS, RustFS, SILO, Hetzner, IONOS, Wasabi, B2).
- Test helpers `RustFsTestServer` and `SiloTestServer` (Testcontainers; https with a generated certificate that the test
  pins).
- Exit: contract tests against both, tagged Integration. Large pack (multipart), conditional put, listing paging, an
  unknown certificate refused with the key in the message.

### Task 4: P3 – Server and console
Kind, entity and migration, credential kind, API (create/probe/import, update, gc; removing keeps the bucket's data, as
with directories, so it can be added and imported again), `RepositoryManager`, volumes and stats, metrics, the console dialog and warning, the admin guide (`### S3
repositories` after the proxies section, plus updates of :342, :496, :501).

Exit: API tests against RustFS:
- a backup job into S3, then incremental;
- full restore, file-level restore, instant recovery;
- SQL point in time;
- a copy job into S3 and one out of it;
- a tape job from S3;
- GC with the minimum storage time;
- a second server (new catalog) imports the bucket.

Deploy.

### Task 5: P4 – S3 repositories on a proxy
Protocol arguments, `RepositoryHost`, agent cache directory, capability, create on a proxy.

Exit: API test with the in-process proxy agent: the server's repository connection carries no chunk data; a copy job
from a directory on the proxy into its S3 repository runs on the proxy (`CopyObject`). Deploy.

### Task 6: Lab
- RustFS on a lab VM, TLS with a self-signed certificate, pinned in the console.
- Checks:
  - S1: copy job from the NAS repository on the Linux test proxy → S3.
  - S2: a backup job directly into S3.
  - S3: restores (full, file-level, instant recovery) from S3.
  - S4: GC with the minimum storage time.
  - S5: S3 held by the Linux test proxy.
  - Throughput noted per check.
- Runbook rows. A real provider afterwards, once the user provides a bucket.

Each task: tests green (full suite), admin guide and runbook, commit, deploy on the test server (check sessions first).
Nothing on production machines.

## Verification

- **Unit:** contract tests on the fake; ObjectStoreRepository fault tests; GC policy; lease; TLS pin refusal.
- **Integration (Docker):** contract tests on RustFS and SILO; API tests of Task 4/5 against RustFS; full suite green
  before each commit.
- **Lab:** checks S1–S5 on the test server with RustFS (test objects only), full verify of a copy in S3,
  throughput per path, the S3 request count from RustFS metrics where available.

## As built

### Approach (differs from the design above in one point)
`ObjectStoreRepository` is not a class of its own: it opens a `LocalDirectoryRepository` whose directory is the local
cache, with an internal `ObjectStoreBackend` behind it. Writers, deduplication, imports, SQL Server backups, GC and
verify stay one code path for directories and buckets. The backend is used where the file system was:
- `PackStore`: sealing uploads the pack; sealed packs are read by range requests; trailers by two; packs listed from the
  bucket; index segments mirrored.
- Commit of restore points and SQL Server backups: files, then the manifest without overwriting; deletes remove the
  manifest first; at open the cache is synced with the bucket; GC removes leftovers after the safety window.
- Lease `owner.json`; quick verify by HEAD per pack and a listing of the object's files; full verify by read plan.

### P1 (2026-11-27, `ab1b8ec`)
`IObjectStore`, `ObjectStoreBackend`, `ObjectStoreRepository`, `FakeObjectStore`; contract tests on the fake; tests for
an empty cache, request-free reuse, a missing manifest, a failed upload, the lease, GC age.

### P2 (2026-11-27, `c8eef47`)
`Backdafuckup.Storage.S3` (`S3ObjectStore`, `S3Settings`) on AWSSDK.S3 4.0.104.12; `S3TestServer` for RustFS 1.0.6
and SILO (pgsty, release 2026-11-12) with a pinned test certificate; client tests and the contract on both.

### P3 (2026-11-27, `ab9afc6`)
`RepositoryKind.ObjectStore`, `ObjectStoreSettings` (jsonb) and an `ObjectStorage` credential, migration
`ObjectStoreRepositories`; `ObjectStoreRepositories` (settings, cache directory, installation id, probe);
`RepositoryManager` opens them; create/import, probe and settings endpoints; console (add, test, pin, chips, settings);
admin guide. API test against RustFS (backups, copies in and out, GC, re-import); page test.
- Lab (runbook S1–S4): passed. Found: full verify asked once per chunk (188 s for 5,511 chunks); now by read plan.

### P4 (2026-11-27, `18c4b21`)
`ObjectStoreArgs` in the repository connection's open and create arguments (keys in memory on the proxy only; its
`ToString` hides the secret); `RepositoryHost` opens and creates object-store repositories with the cache in the agent's
data directory (`object-stores/<id>`), lease owner "proxy <name>"; capability `repository-s3-v1`; create on a proxy
probes there; settings changes close it on the proxy and reopen it through the manager (reverted on failure); console
offers only proxies with the capability. API test: a proxy holds an S3 repository on RustFS and copies into it from its
directory on its own, the server's connection carrying no chunk data.
- Lab (runbook S5): passed. 2.06 GB copied on the proxy in 40 s (51 MB/s, S1 through the server 27 MB/s); the
  server's connection to the proxy carried 33 KB.

### Open
- A real provider in the lab, once a bucket and key are provided.
- Encryption and immutability: their own spec, next.
