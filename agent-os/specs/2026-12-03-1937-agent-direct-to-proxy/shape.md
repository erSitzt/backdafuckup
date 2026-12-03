# Computer agents send directly to the proxy — Shaping Notes

## Scope

The agent of a computer (whole-computer and folder backups) sends its backup data directly to the backup proxy that
holds the job's repository, over the proxy's data port (TCP 9556), instead of through the backup server. The server
keeps the control: snapshot, offers (hash first), disk and tree indexes, the commit. Restores onto the computer are out
of scope for now; they keep going through the server.

## Decisions

- **Backups only** (user, 2026-12-03): disk images and folder backups. Restores onto the computer later.
- **Fallback automatic** (user, 2026-12-03): a computer that cannot reach the proxy sends through the server as before;
  the session log names why (each address, the port and the error).
- **No settings:** the direct path is used whenever the repository is on a proxy that announces `agent-upload-v1` and
  the agent announces `machine-direct-v1`.
- **Own small upload protocol on the data port** (`BDFUAGU1`): the agent libraries are netstandard2.0/net48 and cannot
  link the proxy-to-proxy lane protocol; the token grants nothing but storing records into the lent writer.
- **The server checks before it commits:** the chunks an agent reports as stored are looked up with one batched
  `TryReuse` over the server's own repository connection; missing ones are sent again through the server. The proxy
  checks every record against its id, so nothing can be stored under another chunk's id.
- **Address choice:** proxy addresses in one of the computer's subnets first, then the others; the agent probes all at
  once (3 s) and takes the first in that order.
- **Folder backups:** the agent cuts, hashes and offers file content like disk chunks (hash first now also for folders),
  with the same chunk boundaries as the server's `FileTreeBuilder`; the tree stream carries chunk ids (`BDFUTRE1` v2).
- **Linux proxies open their data port in an active ufw/firewalld themselves** or report that they cannot.
- Related, separate: the catch-up gets a setting whether it reruns computers that failed for other reasons than being
  off (user, 2026-12-03), after this spec.

## Context

- **Visuals:** none.
- **References:** the computer backup protocol (hash first), the proxy data port and lent writers (proxy-to-proxy
  backups and copy push), the data path view. See references.md.
- **Product alignment:** roadmap Phase 2, computer backup ("hash first; send only the chunks the repository lacks") and
  proxy data movers ("the data does not pass the backup server"). Baseline in the test installation: the first full of a
  1 TB workstation through the server took 5 h 42 min at 45–85 MB/s.

## Standards Applied

- console/help-and-hints — the data path view and any console text.
- docs/manual-style — the manual chapters on computer backup, proxies and requirements.
