# Standards for Backup Copy Jobs

The conventions of the foundation spec apply (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`), and those of
the proxy data movers spec (`../2026-11-24-1246-proxy-data-movers/standards.md`):
- only public, documented interfaces; nothing taken from a purchased product;
- never destroy or change what we did not create;
- errors and log lines name the place (repository, proxy, host, path, port);
- one owner per repository; nothing synchronous over the network; a commit is either known or reconciled;
- docs and code in English; no internal names, addresses or descriptions of our environment in committed files.

## Additions for this spec

### A copy never touches its source
Copying pins the source object and reads it. Nothing else touches the source: no catalog row of the source changes, and
no change token is carried into the copy. Retention and deletes of copies can therefore never release the source's
change tracking, and source retention never counts copies.

### A copy is only available after verify
The catalog row is `Creating` until the import is committed and a quick verify on the target's host passed. A copy
that fails verify is deleted and its item marked failed; nothing half-written becomes a restore point.

### Repository interfaces only
The copy core uses only the repository transfer interfaces (`IRepositoryTransfer`, `IChunkLocator`, imports, verify),
never a concrete repository class, so S3 repositories fit later without changes to copy jobs.

### Every path says why
Each object's data path (on one proxy, proxy to proxy, through the server) is chosen per object and logged with the
reason, also every fallback.
