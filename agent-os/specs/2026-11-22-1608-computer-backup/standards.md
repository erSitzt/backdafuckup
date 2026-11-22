# Standards for Computer Backup

The conventions of the foundation spec apply (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`), and those of the later specs:
- only public, documented interfaces (Microsoft Learn, ECMA/standards documents, the hypervisors' public APIs); nothing taken from a purchased product;
- never destroy or change what we did not create;
- errors and log lines name the place (computer, disk, volume, host, port);
- docs and code in English; no internal names, addresses or descriptions of our environment in committed files.

## Additions for this spec

### The source computer stays as it is
- The agent creates and deletes only its own VSS snapshots (non-persistent, `VSS_CTX_BACKUP`). Backups are copy-only by default, so other backup tools and SQL Server log chains are not disturbed.
- No settings of the computer are changed to make a backup or a later P2V work. Flushing the SYSTEM hive (`RegFlushKey`) is allowed: it changes no configuration.
- Reads are background priority by default on workstations, and the computer is kept awake only while a backup runs.

### The server trusts nothing it did not check
- Every uploaded chunk is decoded and its SHA-256 compared with the id the agent named before it is stored.
- A chunk the agent says is unchanged or already stored is accepted only when the server finds it (base index or repository); a few such chunks per disk and run are requested anyway and checked (audit).
- A disk is complete only when every chunk index was offered or covered by a zero run.

### One agent, two runtimes
The agent logic stays in `Backdafuckup.Agent.Core` (netstandard2.0) so that the .NET Framework 4.8 build keeps working on older Windows; Windows-only code lives in `Backdafuckup.Agent`. The protocol uses HTTP/1.1 and plain JSON or simple binary records.

### Restored images, not changed sources
Fixes that make a restored Windows boot on other hardware are applied to the restored copy only: as byte patches inside the SYSTEM hive's own clusters (no NTFS metadata written), through a layer over the restore point. A hive that is not clean gets no patch, only a warning.

### Recovery media hold no secret
The media carry the server's address and certificate pins only. A restore tool is admitted by a pairing code that an operator approves in the console; its credentials are temporary and tied to one computer.
