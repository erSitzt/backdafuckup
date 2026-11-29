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
