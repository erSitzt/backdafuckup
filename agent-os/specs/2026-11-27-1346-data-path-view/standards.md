# Standards for the Data Path View

The conventions of these specs apply:
- foundation (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`): .NET 10, nullable, warnings as errors, async
  I/O with the cancellation token last; REST under `/api`, ProblemDetails; format versions everywhere; xUnit with the
  categories Unit, Integration (Docker, Testcontainers) and Lab;
- proxy data movers (`../2026-11-24-1246-proxy-data-movers/standards.md`): only public, documented interfaces; errors
  name the place; nothing synchronous over the network; new agent behaviour behind a capability;
- users, roles and audit (`../2026-11-22-2200-users-roles-audit/standards.md`): deny by default, every endpoint states
  its role; session data only within the user's scope.

Docs and code in English; no internal names, addresses or descriptions of our environment in committed files.

## Additions for this spec

### Measured where it is counted already
The recording reads counters the runners keep anyway (read, stored, sent, written per disk, object or archive). It never
adds work per chunk or per network buffer. A flow's report is an assignment of cumulative values.

### Cheap and switchable
- One timer for all sessions, every 30 seconds.
- Pushes go only to the session's group; the path is written to the database at most once a minute and at the end.
- Interfaces are resolved once per peer and cached.
- Switched off, nothing is counted, timed, pushed or resolved: the path is shown without numbers.
- Its own cost is exported as metrics.

### Averages, not samples
No per-second history. Edges keep Ø since start (over the time they carried data), Ø of the last 15 minutes, and bytes
per 15-minute bucket.

### The path never lies
An edge appears only for a route a runner actually took (after fallbacks). A number appears only when it was measured.
An interface appears only when it was resolved: never a guess presented as fact; unknown stays "unknown".
