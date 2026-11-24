# Standards for Proxy Data Movers

The conventions of the foundation spec apply (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`), and those of the later specs:
- only public, documented interfaces (vendor documentation, standards, the platforms' public APIs); nothing taken from a purchased product;
- never destroy or change what we did not create;
- errors and log lines name the place (proxy, host, disk, volume, path, port);
- docs and code in English; no internal names, addresses or descriptions of our environment in committed files.

## Additions for this spec

### One owner per repository
Only one process ever opens a repository: the server for its own, the proxy agent for one it hosts. Writers, pins, GC
protection and read plans live there; the server reaches a proxy's repository only through the repository protocol.

### Nothing synchronous over the network
Repository calls that cross the network are asynchronous and batched; no sync-over-async, no RPC timeouts on long
operations (they are cancellable and report progress).

### A commit is either known or reconciled
A commit whose answer was lost is "outcome unknown", never "failed": the catalog row stays and is reconciled with the
repository when its proxy is back.

### Disks are prepared only when meant
A proxy prepares disks for repositories only after its opt-in is on. It touches only blank LUNs of the target the admin
named, identified by serial, checked again right before writing, after the admin typed the disk's identity. Source disks
stay read-only. A repository root must be the expected mounted file system before anything is created there.

### Proxies keep working without anyone on them
Whatever a repository proxy needs (iSCSI node settings, mount units, service drop-ins) the agent does itself and shows
first; what it cannot do safely it reports in the console (see the proxy-out-of-the-box rule of the proxy specs).
