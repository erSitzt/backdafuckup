# S3 Repositories — Shaping Notes

## Scope

A repository kind on S3-compatible object storage. It is a full repository, like a directory: backup jobs write into
it, copy jobs copy into and out of it, and every restore (full, file-level, instant recovery, SQL Server point in
time), verify, garbage collection and tape read from it directly. The backup server talks to S3 by default; optionally
a backup proxy holds the S3 repository, as it holds a directory today.

## Why

- Copy jobs (spec `2026-11-26-1108`) made a second copy possible: in-house, or at another site of the customer's own
  network.
- Smaller environments only have an internet provider as a second fire compartment. S3 is the standard there, and the
  copy jobs spec required that copy jobs work against S3 repositories unchanged.
- The repository formats were written with this in mind: write-once chunks, packs, indexes and manifests
  (`agent-os/product/tech-stack.md`). Only the file-system mechanics are missing on S3: sealing packs by rename,
  committing by atomic rename, the owner lock, positional reads, mtimes and free space.

## Decisions by the user (2026-11-27)

| Topic | Decision |
|---|---|
| Role | A full repository (backups, copies, all restores directly from S3). Not only a copy target, not (yet) a scale-out capacity tier. |
| Providers | AWS S3, self-hosted (RustFS, the MinIO community fork, Ceph RGW, NAS S3 services) and EU providers (Hetzner, IONOS, Wasabi, Backblaze B2). Generic S3 API, provider quirks as settings. |
| Encryption | Its own spec, right after this one (for all repositories). Until then the console warns on S3 repositories that the data lies at the provider unencrypted. |
| Who talks to S3 | The backup server; optionally a proxy that holds the S3 repository (e.g. one in a DMZ with internet access). |
| Client | AWSSDK.S3 (Apache-2.0), with path-style addressing and "checksums only when required" as settings. |
| Tests and lab | Automated tests against RustFS and the MinIO community fork (SILO), not upstream MinIO (in maintenance mode). Lab with RustFS; a real provider when a bucket is provided. |
| GC on S3 | Cheap and configurable: fully dead packs are deleted; repacking only from 50 % unused and after a minimum storage time per repository (default 0 days, e.g. 90 for providers that bill early deletes). |
| Visuals | None; the console follows the existing repository dialog. |

## Constraints noted

- Same formats as directories (packs, index segments, BDCK records, chunk indexes, manifests), so a bucket's content
  is understood by the same code and can be copied, imported and verified alike.
- Reuse checks never cost a request: the pack index is kept locally (rebuildable from the packs' trailers).
- Removing an S3 repository from the console keeps the bucket's data, as with directories; it can be added again and
  is imported.
- We never delete a bucket or objects outside the repository's prefix.
- Immutability (object lock) and client-side encryption are the next spec; the layout must leave room for both (write-
  once objects, the BDCK "encrypted" flag, the pack header flags).

## Context

- **Visuals:** none.
- **References:** `LocalDirectoryRepository` (formats, commit, GC), repositories on proxies (`RemoteRepository`,
  `RepositoryHost`), copy jobs (`RepositoryCopier`, `CopyPaths`), the clients with pinned TLS keys. See `references.md`.
- **Product alignment:** roadmap "Offsite / immutable copy" step 2; mission "works with the storage smaller businesses
  usually have (SMB, NFS, S3)"; tech stack "Object storage: S3-compatible".

## Standards applied

The foundation, pack-file, proxy data mover, copy job and users/roles (security) conventions; additions in
`standards.md`.
