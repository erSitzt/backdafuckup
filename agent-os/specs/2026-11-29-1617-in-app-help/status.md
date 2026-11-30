# Status: In-App Manual and Context Help

Done on 2026-11-29; deployed on the test server; runbook M1–M5 passed.

| Task | Commits | Notes |
|---|---|---|
| 1 Spec | `1246f9c` | |
| 2 P1 help system | `480d2a6` | Markdig 1.5.0; `/api/help/*`; help drawer, `/help`, ManualLink, Term, EmptyState, Hint; titles as h1. |
| 3 P2 manual | `312afb1` | 40 chapters and 36 page topics, drafted by five writers by area, then checked and merged; the admin guide became `docs/internals.md`. |
| 4 P3 hints | `cebd7b4`, `cc89535`, `63d3eb2`, `8943145` | Three sweeps in worktrees (jobs and sources; restore, Kubernetes and history; infrastructure and administration); FieldNote for switches and checkboxes; a test checks labels and every link into the manual. |
| 5 P4 getting started, empty states | `69e0268` (server), `6f45351` | A panel above the Home cards instead of a card: it is not part of anyone's layout. |
| 6 P5 tour | `69e0268`, `c18d762` | Stops in `docs/manual/tour.md`; a test keeps them in menu order. |
| 7 Review | `d80517b` | Temporary local users per role (the test server has no directory sign-in). |

Fixes found along the way: `10bc9ad` (a copy job's target repository, Windows update order, systemd paths), `bd81bae`
(messages name History), and in the sweeps: the Guest Agents page for non-administrators, the restore menu of
cluster-scoped rows, computer jobs on Backup Jobs, proxy capability names, the import message with counts, tape times
labelled UTC.

Open, for the user to decide: editing a pool's or vCenter's account; the unused "Max concurrent tasks" of repositories;
removing a scale-out repository; `Kestrel:Certificates:Default` and the `BDFU_` prefix for paths; tape schedules in UTC
only; the outdated third-party list under About; German.

Resolved on 2026-11-30: the third-party list (About shows THIRD-PARTY-NOTICES.md, `51fb41f`); computer and
cluster rows and the computer job summary (`b05e443`); `Kestrel:Certificates:Default`, `BDFU_Paths__…` and the
Windows firewall rule (`6f2826b`); changing a pool's, vCenter's or cluster's account and going back from a cluster's
agent to direct access (`b5a735d`); tape time zones (`c9c78c3`); removing a scale-out repository (`cdea701`); Max
concurrent tasks (`16a2a30`). Still open: German. The key ring bound to the machine on Windows (DPAPI) is resolved by
its export with a passphrase and `import-keys` (`b110a37`). Restore points taken with VSS are in the SQL catalog
(`VssFull`, restorable and publishable at their snapshot's time, `237a680`), so SQL publishers reach them on the SQL
Server page too.
