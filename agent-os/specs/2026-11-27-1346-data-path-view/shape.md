# Data Path View — Shaping Notes

## Scope

A running session shows which way its data and metadata take: sources (hypervisor storage, Kubernetes volumes,
computers), backup proxies, the backup server, repositories (directories, extents, S3 buckets) and tape drives, with
the measured throughput of every hop and the network interface it uses. A finished session shows the same picture from
what was recorded. The recording can be switched off.

## Why

- Since proxies back up, copy and write tape themselves (specs `2026-11-24-1246`, `2026-11-26-1108`,
  `2026-11-27-0924`), the path of a session is no longer obvious: on the proxy that holds the repository, proxy to
  proxy over the data port, through the server, or up to S3. Today it is only told in log lines.
- Bottlenecks (a 1 GbE link, an internet uplink, NBD over a management network) are what administrators look for when
  a job is slow. The pipeline already measures the busy share of source, processing and target, but nothing ties it to
  the machines and links.

## Decisions by the user (2026-11-27)

| Topic | Decision |
|---|---|
| Purpose | "With all our repos and proxies and sources, a graphical representation in the running job, which way the data/meta is taking and performance is measured." |
| Detail over time | No per-second data. For long-running jobs the average throughput must be visible: Ø since start and Ø of the last 15 minutes / hour. |
| Views | Of the prototypes, the stage view (source → read → process → transfer → store, A) and the network view (networks as bands, B). Default is a condensed form, collapsed, with tooltips, that expands into A and B (E). |
| Motion | The arrows are animated (moving dashes, faster for more throughput). |
| Load | The recording's load must be watched and it must be switchable off. |
| Go | "Go for it and deploy" (after S3 P4). |

## Decisions taken while shaping (defaults, to be revised on request)

- **Counted where we already count.** Edges are fed from the per-disk and per-object counters the pipeline, the copy
  and the tape writers already keep (read, stored, sent, written). No counter is added in a hot loop; the repository
  connections are shared between sessions anyway, so a counter there could not be split by session.
- **Interfaces by address.** The network interface of a hop is found once per hop from the addresses involved: on the
  server by a route lookup to the peer, on a proxy from the interfaces its agent reports at connect (name, addresses
  with prefix, link speed), matched by subnet. Networks (the bands of B) are the IP subnets.
- **Cadence.** Live numbers every 30 s, only to clients that have the session open; 15-minute buckets per edge are kept
  with the session (a few hundred bytes per edge for a day).
- **Session kinds.** Backups (VMs on XCP-ng and vSphere, array snapshots, Kubernetes, computers), copy jobs, chain
  moves, tape jobs and restores of whole VMs. Instant recovery, file-level and SQL Server restores show their path
  without numbers at first.
- **Out of scope:** per-object path chips in the tasks table (prototype C) and the 15-minute bar chart (prototype D)
  come later on the recorded buckets; dark mode (the console has none yet).

## Context

- **Visuals:** design canvas with five artboards (A stages, B networks, C per object, D long run, E condensed); a
  private artifact, not in the repository. Described in `plan.md` → Console.
- **References:** see `references.md`.
- **Product alignment:** roadmap "proxies as data movers" and "offsite copies" made the paths many; the console's
  promise is that an administrator sees what a session does without reading logs.
