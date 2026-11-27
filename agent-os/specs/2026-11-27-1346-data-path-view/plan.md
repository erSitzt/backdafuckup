# Plan: Data path view

## Context

Sessions run in many places now: on the proxy that holds the repository, from proxy to proxy over the data port,
through the server, up to S3, onto tape on a proxy. The console shows rates and the busy share of source, processing
and target per VM, but not where the data goes; that is in log lines only (`BackupSessionRunner.BackupDiskAsync`,
`CopySessionRunner.Routes`, `TapeSetWriter`). The user asked for a graphical representation of the path with measured
throughput, condensed by default and expandable into a stage view and a network view, with averages instead of
per-second data, and a recording that can be switched off.

## Design

### Model (Contracts, `DataPath.cs`)

`DataPathDto` (format version 1), kept per session:
- `Recording` (false when switched off: the path without numbers), `StartedUtc`, `UpdatedUtc`, `BucketSeconds` (900).
- `Nodes`: `DataPathNodeDto(Id, Kind, Name, Detail)` with `Busy` (0..1, the stage load of what runs there).
  - Kinds: `Source` (hypervisor storage, cluster, computer), `Proxy`, `Server`, `Repository`, `Bucket`, `Drive`,
    `Target` (where a restore writes).
  - Ids are stable within a session: `source:<connection>/<storage>`, `proxy:<id>`, `server`, `repository:<id>`,
    `bucket:<repository id>`, `drive:<id>`, `target:<connection>`.
- `Edges`: `DataPathEdgeDto(Id, From, To, Kind, Transport)`.
  - `Kind`: `Data` or `Metadata`.
  - `Transport`: as the logs and disk metrics name it today: `hotadd`, `nbd`, `nbd-direct`, `http-export`,
    `array-vmfs`, `agent`, `mover`, `repository lane`, `data port`, `local`, `s3`, `tape`.
  - `Bytes`, `ActiveSeconds` (time with at least one flow on it), `AverageBytesPerSecond` (`Bytes / ActiveSeconds`),
    `RecentBytesPerSecond` (last 15 minutes), `Buckets` (bytes per 15 minutes since `StartedUtc`), `Active` (bytes
    moved in the last tick: the console animates only these).
  - `FromInterface` / `ToInterface`: `DataPathInterfaceDto(Name, Address, Subnet, SpeedBitsPerSecond)` when known (P2),
    `LinkUse` (rate / the slower known link speed).
- `Bottleneck` (an edge or node id) and `BottleneckReason`, by the rule in P2.

`SessionSummaryDto` gets `Path`: `DataPathSummaryDto(Chain, BytesPerSecond, Bottleneck)` for the sessions list,
derived from the stored path.

### Recording (Server, `Engine/DataPaths.cs`)

- `DataPaths` (singleton): one `DataPathRecorder` per running session, created by the runners.
- A runner declares a **flow** when it has decided the route of a disk, an object, a tape archive or a restore: the
  legs from the source to the target, each with the counter it is measured by (`Read`, `Stored`, `Sent`, `Written`),
  plus metadata legs to the server. `DataFlow.Report(read, stored)` sets the flow's cumulative counters. It is called
  where progress is reported already (every 1–2 s), so it adds an assignment, not a count in a hot loop.
- Edge bytes are the sum of their flows' counters; ended flows keep their final values.
- A 30-second tick (one timer for all recorders) computes rates, the recent window and the 15-minute buckets, pushes
  `DataPathUpdated(sessionId, path)` to the session's SignalR group only, and every second tick writes the path to the
  session row. The end of the session writes it once more and drops the recorder.
- Off (setting): the recorder keeps the nodes and edges (the path the server knows anyway), ignores reports, has no
  tick and no pushes; the stored path says `Recording = false`.

### Hooks (where routes are decided)

- **Backups** (`BackupSessionRunner.BackupDiskAsync`, all four branches):
  - read on the proxy that holds the repository;
  - NBD read by the holder or another proxy (`NbdOnProxiesAsync`);
  - proxy to proxy over the data port;
  - through the server, also for a reader on a proxy whose disk is tunnelled.
  - Read leg from the source to the reader by `Read`; legs from the reader to the repository by `Stored`; an S3
    repository adds a leg to its bucket by `Stored`.
  - Computers (agent) and Kubernetes (mover) go through the server.
- **Copy jobs and chain moves** (`CopySessionRunner`, `ChainMover`): by `CopyRoute`:
  - on the proxy: repository → repository on that proxy;
  - proxy to proxy: source holder → data port → target holder;
  - server: source → server → target.
  - Measured by the bytes sent (progress lines while an object is copied, not only at its end).
- **Tape** (`TapeSetWriter`): repository → writer (server or the proxy that holds both) → drive, by the bytes written.
- **Restores of whole VMs** (`RestoreSessionRunner`): repository → server → target host, by the bytes written.

### Interfaces (P2)

- The proxy agent reports its interfaces at connect: name, addresses with prefix, link speed, whether it has the
  default route (`ProxyHostInfo.Interfaces`, capability `host-interfaces-v1`).
- The server finds its own interface for a peer by a route lookup (as instant recovery finds its NFS address), and
  maps the local address to the network interface: name, prefix, speed. Cached per peer for 10 minutes.
- A proxy's interface for a peer: the one whose subnet holds the peer, else the one with the default route.
- Peers per leg are the addresses already known:
  - proxies (hello addresses, the data port endpoint used);
  - the server as each proxy reaches it;
  - the S3 endpoint (resolved);
  - the hypervisor connection or NBD endpoint where the session knows it.
- HotAdd and array LUNs are local to the reader: no network.
- **Bottleneck rule:** the edge with the highest link use when it is ≥ 85 %; else the busiest stage when its load is
  ≥ 85 % (source, processing, target, as measured today); else none ("balanced").

### Load and the switch

- Setting `dataPath.recording` (default on), `GET/PUT /api/settings/data-path` (Administrator), a switch under
  Settings → Sessions.
- Prometheus:
  - `bdfu_data_path_recorders` (gauge);
  - `bdfu_data_path_tick_seconds` (histogram of the time a tick takes for all recorders);
  - `bdfu_data_path_pushes_total`.
- The admin guide says what the recording costs and how to watch it.

### Console

- **Sessions list:** one line per session: the chain (`source › proxy › repository`), Ø from the source and a bottleneck
  chip.
- **Session page:** a card *Data path* between the tiles and the disks.
  - **Collapsed (default):** for each distinct route a chain of node chips and edges.
    - A thin bar under each node shows its busy share.
    - Each edge carries Ø and its transport, with animated dashes: faster for more throughput, static when idle or
      with reduced motion.
    - A dashed chip stands for the server's metadata.
    - Tooltips name interface, network, Ø since start, Ø last 15 min, bytes moved, busy and link use.
  - **Expand → Stages:** columns by stage (source, read, process, transfer, store), metadata edges dashed to the
    server, the bottleneck marked, and a table per hop.
  - **Expand → Networks:** a band per subnet (name, link speed), nodes in the band of the interface their data
    edge uses, and a table per link.
- Live by `DataPathUpdated`; a finished session renders the stored path.

## Tasks

### Task 1: Save spec documentation
This folder: `plan.md`, `shape.md`, `standards.md`, `references.md`. Roadmap entry "Data path view (in progress)".
Commit.

### Task 2: P1 – model, recorder, hooks, API, switch
- Contracts, `DataPaths`/`DataPathRecorder`/`DataFlow`, migration `DataPath` (jsonb `sessions.data_path`).
- Hooks for backups, copies, moves, tape and restores.
- API:
  - `GET /api/sessions/{id}/data-path` (session scope as the other session endpoints);
  - `ILiveClient.DataPathUpdated`;
  - the summary on `SessionSummaryDto`;
  - the setting and its endpoints;
  - Prometheus metrics.
- Tests:
  - **Unit:** buckets, averages over active time, the recent window, ended flows, off mode.
  - **API:** a backup through the in-process proxy has its nodes, edges and bytes; a copy from proxy to proxy; a tape
    job; the switch off leaves the path without numbers.
- Deploy.

### Task 3: P2 – interfaces and bottleneck
- Agent interfaces in the hello, the capability, server interfaces by route lookup, subnet matching, link use, the
  bottleneck rule, peers per leg.
- Tests:
  - **Unit:** subnet matching, a peer through the default route, link use, the bottleneck rule.
  - **API:** the proxy's interfaces reach the path.
- Deploy.

### Task 4: P3 – console
- `DataPathStrip`, `DataPathStages`, `DataPathNetworks` components (SVG, MudTooltip, CSS animation with
  `prefers-reduced-motion`), the card on the session page, the sessions list line, the settings switch.
- bUnit tests: the strip shows the chain, Ø and the bottleneck; a tooltip's content; expand to both views; the
  switched-off note.
- Admin guide. Deploy.

### Task 5: Lab
- Runbook section "E. Data path view":
  - a backup read on a proxy into a repository on another proxy (data port);
  - a copy into S3 on a proxy;
  - a tape job;
  - a restore.
- For each: the views, the interfaces and Ø against the TCP counters of the machines; the same job with the
  recording on and off (duration and throughput, goal < 1 % apart), and the tick metric.
- Results in the runbook and the spec's As built.

Each task: full suite green, docs, commit, deploy on the test server (check sessions first).

## Verification

- **Unit:** the recorder's numbers; interface matching; the bottleneck rule.
- **API:** paths of backups, copies, tape and restores, with and without the recording.
- **bUnit:** the card's three forms.
- **Lab:** the views against measured TCP bytes; the overhead with the recording on and off.

## As built

### Differences from the design above
- **The summary's rate** is the Ø of the main route's first hop (what the session takes from its source), not of its
  last: later hops carry less after deduplication and compression, so "end to end" said little (seen in the first lab
  run: 63 MB/s read, 10 MB/s stored).
- **Stages and networks** are one component (`DataPathDiagram`) with two layouts: a row per route, or a band per
  subnet. SVG labels are written as encoded markup (Razor reserves `<text>`).
- **Interfaces** need no capability: the hello's `Interfaces` field is new and optional; an agent from before this version
  sends none and its hops stay without interfaces.
- **Source hosts** (ESXi, XCP-ng hosts, NBD endpoints) are not resolved yet: their hops show the reader's side only when
  its peer address is known; open item.

### P1 (2026-11-27, `b90d115`)
`DataPathDto` and friends; `DataPaths` (one 30 s tick, pushes to the session group, writes at most once a minute and at the
end), `DataPathRecorder`, `DataFlow`, `DataPathRoute`, `DataPathRoutes` (copy, tape, restore), `DataPathSummary`,
`DataPathSettings`; migration `DataPath` (jsonb `sessions.data_path`); hooks in `BackupSessionRunner` (all branches,
abandoned routes removed), `CopySessionRunner`, `ChainMover`, `TapeSetWriter`, `RestoreSessionRunner`;
`GET /api/sessions/{id}/data-path`, `GET/PUT /api/settings/data-path`, `ILiveClient.DataPathUpdated`, metrics.
Found by the tests: a proxy that writes small tape archives sends no progress lines; each finished archive now counts.
- First lab run (the lab Ubuntu VM, XCP-ng NBD read by the Linux test proxy that holds the repository): SR → proxy
  `nbd-direct` 515 MB in 8.2 s (Ø 63 MB/s), proxy → repository `local` 85 MB, metadata to the server.

### P2 and P3
- `HostInterfaces` (Core): this machine's interfaces, the one for a peer (longest prefix, else the default route), route
  lookup. The proxy agent reports its interfaces in the hello; the server keeps the addresses of each control connection.
- `DataPathInterfaces`: interfaces per hop, cached 10 minutes; link use from the slower end; a link at 85 % or more is the
  bottleneck before any stage.
- Console: `DataPathCard` (collapsed, stages, networks), `DataPathStrip` (chains, busy bars, animated dashes, tooltips),
  `DataPathDiagram`, `DataPathLayout`; the session page loads the path and follows `DataPathUpdated`; the sessions list
  shows the chain, Ø and the bottleneck; Settings → Sessions has the switch.

### After P3 (2026-11-27)
- `d201ef7`: the card's header said "end to end" for the first hop's Ø. `7b1fadd` (repositories page, own change).
- `096bdb8`: the interfaces of NBD hops: `INetworkDiskSource` (the XCP-ng NBD reader names the endpoint it connected to:
  the server's interface by route lookup); a proxy reading NBD gets the offered endpoints, the resolver takes the one
  in the proxy's subnet. Open: vSphere NBD/NFC and the HTTP export readers do not name their host yet.
- `6bf7102`: labels of bent edges beside their vertical stretch (they overlapped boxes in the networks view).
- Tape: a standalone drive that presents a refused cartridge again (a VTL) logged the refusal every 10 s; now once per
  cartridge.
- Lab (runbook E1–E5): passed but E4 (tape needs a blank cartridge in the lab VTL). The recording costs 1.3 ms per 30 s
  update; the same job with it on and off differed by 1.2 %, within the source's variance.
- Found with the view: the Windows test proxy had an emulated 1 GbE card (now vmxnet3); the backup server's second NIC
  (now vmxnet3, 10 GbE) carries NBD from the XCP-ng hosts and the traffic to the Linux proxy and the lab S3.
