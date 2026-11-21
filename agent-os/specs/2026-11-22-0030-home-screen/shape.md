# Home screen – shape

## What the user asked for (2026-11-21)

"The home screen is still quite empty, there should be all relevant information at hand, at least upcoming tasks."
Layouts were drawn as a design canvas: A · Overview, B · Timeline, C · Status wall, and a Customize page. The user's choice:
**all of them, A as the default**.

## Decisions

- **Cards, not a fixed page.** 14 cards. The default shows nine: key figures, needs attention, running now, today and
  tonight, next 24 hours, repositories, infrastructure, recent sessions, quick actions. Optional: restore point age,
  instant recoveries, storage snapshots, tape, SQL Server.
- **Per user, with an administrators' default.**
  - `user_preferences` (user, key `home`, JSON).
  - The default for everyone is the setting `home.layout`, saved by administrators (the first endpoint that checks the
    Administrator role).
  - Unknown cards are dropped; cards a newer server adds are appended hidden.
- **One endpoint, per card.** `GET /api/home?cards=…` computes only the sections asked for. The old `api/dashboard` stays.
- **Needs attention** is gathered on the server from what the other pages show (the Prometheus rules stay for alerting).
  Each item has a link; a failed VM has **Retry**.
  - `RunJobDto.Objects` backs up only the VMs named.
  - The session stores them in `Parameters`, and its name says "retry of N VMs".
- **What runs when.** `ScheduleOutlook` lists, from the stored schedules:
  - backup and tape jobs (a tape job after a backup job: "after <job>");
  - SQL Server fulls and system backups, with logs as one line;
  - scale-out rebalance windows.

  Repository maintenance runs after events and has no plan. The estimate is the median of the last five whole successful
  runs; failed runs and retries are left out.
- **Space history.** An hourly sampler writes today's row per repository and extent (400 days).
  - Growth compares with a week ago, or with the oldest sample while the history is shorter (at least two days).
  - Days left only while the repository grows.
- **Status wall** at `/wall`: the main layout renders it without the app bar and menu. The sign-in gate stays.

## Out of scope

Charts of throughput or deduplication over time; more roles than Administrator and user management; notifications
(Prometheus/Alertmanager stays the channel).
