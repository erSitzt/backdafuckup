# Proxy Data Movers — Shaping Notes

## Scope

Backup proxies become **data movers** and **repository hosts**, as the physical proxies of other backup products are: a
proxy that reaches the source (array snapshots over the SAN, HotAdd, NBD) and storage for backups (an LUN over iSCSI or
FC) reads, deduplicates, compresses and writes the backup itself, so the data does not pass the backup server. The server
keeps orchestration, snapshots, change tracking, guest processing and the catalog.

Stage 1: repositories on proxies with backup, full VM restore, verify and garbage collection. Later stages: instant
recovery served from the repository's proxy, file/SQL/AD restores, tape written on the proxy, scale-out extents on
several proxies, copies between repositories.

## Why

Today every byte passes the server: proxies only serve source disks, the pipeline runs in the server, and a repository
is a directory on the server. In the user's environment the storage networks are not routed to the backup server, and
the physical proxies of the current product (two Windows servers, called P1 and P2 here) reach both the source arrays
(HPE Alletra) and the repository storage (HPE MSA). A tape library hangs on P1; LTO-9 needs the data local to it.

## Decisions by the user (2026-11-24)

| Topic | Decision |
|---|---|
| Proxy kinds | One kind with capabilities (HotAdd, NBD, SAN, Tape, repository host); a proxy does what its machine reaches. |
| Proxy choice | Per job *automatic* (default) or a fixed list. Automatic prefers direct (the reading proxy holds the repository), then proxy to proxy, then through the server. |
| Data path | Whoever reads hashes and compresses; the repository takes only missing chunks ("hash first", as computer backups do). |
| LUN setup | By the agent from the console after confirmation: iSCSI login, partition, format, mount. Windows ReFS 64K (NTFS 64K before Server 2019), Linux XFS. |
| Port | Repository proxies accept proxy-to-proxy data on a port (9556/tcp, TLS pinned, one-time tokens), open only while they hold a repository. |
| First repository | A test volume on a Synology NAS at a Linux test proxy; then P1/P2 with their own MSA LUNs (production: every step asked first). |
| Stage 1 | Backup, restore, verify, GC. |
| Roadmap | Next in phase 2, before SMB/NFS/S3 targets. |

## Context

- **Visuals:** none.
- **References:** the computer backup protocol ("hash first"), the proxy tape channel, the proxy's SAN preparation, the
  scale-out chain mover (see `references.md`).
- **Product alignment:** the roadmap listed "a directory on a local volume first, then SMB/NFS/S3"; repositories on
  proxies come before the other targets, which can then hang on proxies too.
- **Design review:** a review of the first design (2026-11-24) added the core seams (no synchronous repository calls over
  the network), a binary repository protocol with lanes and flow control, commit reconciliation, update gating, the
  stricter disk filter and mount checks, and write-through commits on Windows.

## Standards applied

See `standards.md`.
