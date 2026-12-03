# Plan: Computer agents send backup data directly to the proxy that holds the repository

## Context

Today every byte of a computer backup goes agent → backup server (HTTPS 9555) → repository. When the repository sits
on a proxy, the server sends the chunks on over that proxy's repository connection. For a workstation in an
office VLAN that means two hops, one of them through the firewall between the VLANs. The first full backup of a
workstation in the test installation (1 TB read, 344 GB stored) took 5 h 42 min at 45–85 MB/s. The proxy that holds the
repository (on a NAS LUN) now has a card in the workstation's VLAN. The user decided on 2026-12-03 that agents send to
the proxy directly.

## Decisions (user, 2026-12-03)

- **Scope:** backups only, both disk images and folder backups. Restores onto the computer keep going through the server; they come later.
- **Fallback:** if the computer cannot reach the proxy, the backup goes through the server automatically. The session log says why: address, port and error.
- **References:** existing code only. No mockups.
- **Separate, after this spec:** the catch-up gets a setting for whether it also reruns computers that failed for reasons other than being off.

## What exists and is reused

- **Proxy data port TCP 9556** (`src/Backdafuckup.Proxy/ProxyDataPort.cs`):
  - TLS 1.2/1.3 with a self-signed ECDSA key; callers pin its SPKI (`CertificatePinning.SpkiSha256`).
  - Open while the proxy holds repositories. On Windows it gets its own firewall rule.
  - The server knows the endpoints and the pin: `ProxyAgents.DataPort(holderId)`, `ProxyAgents.cs:875`.
- **Lent writers:**
  - `IProxyHostedWriter.GrantAsync(base)` calls `RepoOp.GrantWriter`, which returns a one-time token (32 bytes, claimed within 5 min, revoked when the writer ends). Code: `RepositoryHost.cs:736`, `Claim` at `:71`, `HandleLentAsync` at `:1269`.
  - `PutEncoded` on the proxy decodes and checks every `BDCK` record against its id, so nobody can store wrong data under another chunk's id.
- **The agent already produces `BDCK` v1 records** (`Agent.Core/Machine/ChunkRecord.cs`). Today the server only relays them (`DiskBackupPipeline.Prehashed.cs:241`).
- **Subnet helpers:** `HostInterfaces.For/Nearest/SubnetOf` (`Core/Proxies/HostInterfaces.cs:65-110`). Today only the data path view uses them.
- **Hook:** `VmBackupRequest.PreferredProxyId` is passed to `ComputerProvider.BeginBackupAsync`, which ignores it so far.
- **Fallback pattern:** the proxy-to-proxy fallback (`BackupSessionRunner.cs:1529-1552`, `DirectSourceMemory`) and copy push (`CopyPaths.Push`).

## Design

### What moves and what stays
- **Stays on the server:**
  - the snapshot;
  - the offers (hash first, base compare, audit chunks, `TryReuse`);
  - the disk index, blobs, the commit and the VSS finish.
- **Moves to the proxy:** only the chunk uploads, i.e. today's `PUT disks/{key}/chunks`, which carry more than 99.9 % of the bytes. Offers for 1 TB come to about 40 MB.

### Grant and address choice
- The server adds `MachineNext.Direct { ProxyName, Endpoints, Pin, Token }` when it hands a disk to the agent and all of these hold:
  - the writer is proxy-hosted;
  - the proxy announces `agent-upload-v1` and has a data port;
  - the agent announces `machine-direct-v1`.
- The token comes from `GrantAsync(baseRestorePointId)`, one per disk.
- **Endpoint order for this computer:**
  - first, proxy addresses in a subnet of the computer's addresses (`HostInterfaces` with the proxy's `Interfaces` and the agent's `IpAddresses`);
  - then the other addresses, in the order the proxy reported them;
  - link-local addresses are left out.
- The agent tries a TCP connect to all endpoints at once, with a 3 s timeout. It takes the first endpoint that answers, in that order.

### Agent → proxy wire protocol (new, on the data port)
- **Why a protocol of its own:**
  - Agent.Core and Agent.Protocol are netstandard2.0, and the agent also builds for net48. They cannot link the lane protocol in Storage (WebSocket framing over TLS, RepoOp JSON).
  - A small upload protocol keeps the agent simple.
  - It gives the token one right only: storing records into the lent writer.
- **TLS:** `SslStream` with the pin from the server. The SPKI parsing is reused from `ServerCertificatePin`.
- **Preamble:**
  - Hello: magic `BDFUAGU1`, then the token.
  - Answer: a status byte and a reason, like `ProxyDataPreamble`. `ProxyDataPort` dispatches on the magic.
- **Frames agent → proxy:** `[seq u32][chunk id 32][len u32][BDCK record]`.
- **Acks proxy → agent:** batched; each holds the sequence numbers and a status. An error carries its reason (for example a corrupt record) and closes the connection.
- **Window:** at most 32 MiB unacknowledged.
- **Proxy side:**
  - `Claim(token)`, then the lent writer's `PutEncodedChunkAsync` per frame.
  - Nothing else is allowed on such a connection.
  - The proxy announces capability `agent-upload-v1`.

### Server bookkeeping
- **New request** `POST disks/{key}/stored`: the agent reports the chunk indices it stored at the proxy (acknowledged), with record lengths and its upload time.
- **New `PrehashedSink.ConfirmStoredAsync`:**
  - It checks those ids with one `TryReuseChunksAsync` batch over the server's own repository connection (ids only).
  - Chunks that are present count as received (stored bytes, target time).
  - Chunks that are missing come back in the answer as "send again", and the agent sends them through the server.
  - `Complete` stays unchanged, so the disk index only names chunks that the server saw in the repository.

### Fallback (automatic)
- **Triggers:**
  - no endpoint answers;
  - the pin does not match;
  - the token is refused;
  - the connection drops;
  - a proxy error.
- **What the agent does:** it sends the rest of the disk, and the following disks of this run, through the server as today.
- **Reporting:** the agent reports the reason (`POST disks/{key}/direct-failed`: endpoint and error per address). The session log gets one warning line, like the proxy-to-proxy fallback, for example: "PC-07 could not reach proxy-01 directly (10.0.15.20:9556: timed out after 3 s; …); its data goes through the backup server."
- **Next run:** tries the direct path again.

### Folder mode (P3)
- **Today:** the agent streams changed file content raw to the server (`BDFUTRE1`). The server cuts it into chunks, hashes and compresses it (`FileTreeBuilder`).
- **New:**
  - The agent cuts file content into chunks itself, at the same boundaries as `FileTreeBuilder`, so the restore reader stays unchanged.
  - It hashes the chunks and offers them like disk chunks. Content already in the repository is then not sent at all.
  - It uploads missing chunks directly.
  - The tree stream to the server carries chunk ids instead of content (`BDFUTRE1` v2, capability `machine-tree-chunks-v1`). Old agents keep v1.

### Linux proxy firewall
- If ufw or firewalld is active, the proxy agent opens its data port itself while it listens, as it does on Windows.
- If it cannot, it reports that in the console (rule: proxies work out of the box).

### Console and docs
- **Data path view:** "computer → proxy (direct, address:port) → repository", or as today through the server.
- **Session log:** one line per run names the path.
- **Settings:** none; the direct path is automatic.
- **Manual:**
  - the computer backup chapter (data path, port);
  - `proxies.md` (the data port is also used by computers);
  - `requirements.md` (a row "Computer → backup proxy, TCP 9556");
  - `internals.md` (protocol, token, check, fallback).

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-12-03-1937-agent-direct-to-proxy/` with:
- `plan.md`, `shape.md`, `standards.md`: `console/help-and-hints` and `docs/manual-style` in full, plus "fail loudly with context", placeholders only, and no code from purchased products;
- `references.md`.

Also a roadmap sub-item under Computer backup (Phase 2). Commit.

### Task 2: P1, the proxy side
- The sub-protocol `BDFUAGU1` in `ProxyDataPort` and `RepositoryHost` (claim plus PutEncoded only), capability `agent-upload-v1`, the Linux firewall rule.
- **Tests** (`ProxyDataPortTests`, `LentWriterTests`):
  - the record lands and is acknowledged;
  - a wrong or used token is refused;
  - a corrupt record is refused with its reason;
  - the window is honoured;
  - the token is revoked when the writer ends;
  - other ops cannot be reached.

### Task 3: P2, disk images direct
- **Server:** the grant in `MachineNext`, the endpoint order, `stored` and `direct-failed`, `ConfirmStoredAsync`, metrics and data path, the log lines.
- **Agent** (`MachineBackupRunner`, new `ProxyUploadClient` in Agent.Core): probe, TLS with pin, preamble, framing, window, acks, throttle (existing `ThrottleAsync`), fallback.
- **Tests** (Server.Tests with `FakeComputerAgent` and an in-process proxy that holds the repository, as in `ApiIntegrationTests.ProxyToProxy.cs`):
  - the direct path is used and no chunk goes through the server;
  - an unreachable proxy sends the data through the server, with a log line naming the address and error;
  - a connection lost mid-disk sends the rest through the server;
  - an old agent or old proxy uses the server path;
  - a chunk missing at the confirm is sent again;
  - the restore point verifies and restores byte for byte.
- Docs, full suite, deploy.

### Task 4: P3, folder backups direct
- The agent cuts, hashes, offers and uploads; `BDFUTRE1` v2; the server builds the tree index.
- **Tests:**
  - folder backup direct and through the server give the same tree;
  - unchanged files;
  - an old agent keeps v1;
  - file restore byte for byte.

### Task 5: Live tests and wrap-up
- **A workstation → the proxy in its VLAN:** incremental and a full. Measure MB/s against the baseline of 45–85 MB/s.
- **A lab server:** a computer job (path and address choice).
- **Fallback:** a proxy address that is not reachable (the order on the server is enough; nothing is blocked on the network).
- A folder job on the lab server.
- Runbook rows, roadmap "done", commit, deploy.

**For each task:** full suite green (niced), scan for internal names, commit, deploy when idle. Nothing pushed.

## Verification

- **Proxy unit tests:** the sub-protocol and the token rights.
- **Server integration:** direct and fallback paths, confirm, old agents and old proxies, restore byte for byte, the data path view.
- **Live:** the session log names "directly to proxy-01 (address:9556)". MB/s go above the baseline (the target is the PC's line rate).
