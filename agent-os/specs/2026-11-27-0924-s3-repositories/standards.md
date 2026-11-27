# Standards for S3 Repositories

The conventions of these specs apply:
- foundation (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`): .NET 10, nullable, warnings as errors, async
  I/O with the cancellation token last; REST under `/api`, ProblemDetails; format versions everywhere, write-once, the
  manifest is the commit point; xUnit with the categories Unit, Integration (Docker, Testcontainers) and Lab;
- repository pack files (`../2026-11-16-1804-repository-pack-files/standards.md`): nothing is referenced before it is
  durable; formats refuse what they do not know; damaged packs are never deleted; errors name the repository, the pack
  and the offset; both operating systems;
- proxy data movers (`../2026-11-24-1246-proxy-data-movers/standards.md`): only public, documented interfaces; never
  destroy what we did not create; errors name the place; one owner per repository; nothing synchronous over the
  network; a commit is either known or reconciled;
- backup copy jobs (`../2026-11-26-1108-backup-copy-jobs/standards.md`): repository interfaces only, so copy jobs work
  against S3 unchanged;
- users, roles and audit (`../2026-11-22-2200-users-roles-audit/standards.md`): deny by default, every endpoint states
  its role; secrets never in logs, audit entries or error texts, stored with the credential protector; TLS is never
  turned off, unknown certificates only by a pinned SPKI SHA-256.

Docs and code in English; no internal names, addresses or descriptions of our environment in committed files.

## Additions for this spec

### Nothing is referenced before its object is put
A pack is referenced (by an index segment, by a committed manifest) only after its PUT succeeded. Index files and
blobs of a restore point are put before its manifest.

### The manifest put is the commit
A restore point or SQL Server backup exists exactly when its `manifest.json` exists. The manifest is put last, without
overwriting (a conditional put where the provider supports it). A delete removes the manifest first. Leftovers without
a manifest are removed by recovery and GC.

### The bucket is the truth, the local state a cache
Everything kept locally (the pack index, the metadata cache, the spool) can be rebuilt from the bucket: pack trailers,
manifests, index files. Losing the server's data directory loses no backup.

### Only our prefix, never the bucket
The repository lists, writes and deletes only below its prefix. It never creates or deletes a bucket and never touches
objects outside the prefix; a prefix with foreign objects is refused when the repository is added.

### Requests cost money
No request per chunk where one per pack or per run does: reuse checks are local, read plans fetch runs, quick verify
checks packs by HEAD. Whatever downloads a lot (full verify, repacking) says so in the console and the log.

### Secrets travel only over TLS
The S3 secret key is protected at rest with the credential protector, sent to a proxy only over its repository
connection and kept there in memory, and never written to a log, an error or the audit log.
