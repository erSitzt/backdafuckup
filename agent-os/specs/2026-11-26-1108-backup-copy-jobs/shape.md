# Backup Copy Jobs and GFS Retention — Shaping Notes

## Scope

**Backup copy jobs** copy the restore points and SQL Server backups of selected backup jobs into another repository. The
target can be any existing repository kind: a directory on the server, a repository on a proxy, or a scale-out
repository. A copy is a restore point of its own, with its own retention, and every kind of restore works from it.

**GFS retention** keeps weekly, monthly and yearly points in addition to the newest N. It applies to copy jobs and
backup jobs.

## Why

- Restore points live in exactly one repository today, and tape is the only second copy.
- The roadmap lists "offsite / immutable copy".
- The proxy data movers spec (`2026-11-24-1246`) left "copies between repositories" for a later stage.

Two cases matter:
- **A second copy in-house:** another repository on other storage, e.g. the second production proxy's LUN.
- **Offsite:** a proxy at another site of the customer's own network. It dials out to the server over HTTPS, so that
  site needs no inbound port. Smaller environments only have an internet provider as a second fire compartment; for
  them S3 is the simpler standard, and it follows in its own spec.

## Decisions by the user (2026-11-26)

| Topic | Decision |
|---|---|
| Purpose | Both in-house and offsite over the WAN (bandwidth limit, time window, cheap resume). |
| Source | Selected backup jobs, like tape jobs: their restore points (VMs, computers, Kubernetes) and SQL Server backups. |
| When | Per copy job: immediate (as soon as new points exist, coalesced, with catch-up) or on a schedule. |
| Retention | Own count per object plus weekly/monthly/yearly (GFS). GFS for backup jobs too, in this spec. |
| GFS point | The newest point of each calendar week (Monday start), month and year in the job's time zone; only counts to set. |
| Offsite target | A proxy at the other site holding a repository (exists today). S3 comes next, in its own spec; copy jobs must then work against it unchanged. |
| Data path | Automatic, like backups: on one proxy if it holds both repositories, proxy to proxy if both repositories are on proxies, otherwise through the server. The server path is built first. |
| Encryption, immutability | Later, in their own spec, for all repositories. Until then the copy is as protected as its target; TLS in transit. |
| UI and roles | Simple, like tape jobs; global roles like tape jobs. |

## Context

- **Visuals:** none.
- **References:**
  - tape jobs: selection by backup job, schedule, "after job", the editor;
  - the scale-out chain mover: it copies only missing chunks and verifies afterwards;
  - the tape restore: new ids in the target.

  See `references.md`.
- **Product alignment:**
  - The roadmap's "Offsite / immutable copy" entry is split into three steps: copy jobs (this spec), then S3
    repositories, then encryption and immutability.
  - Repository pack files are in place, so copying reads stored chunks in pack order.

## Found while shaping

**SQL backup sets.** Copied SQL backups would lose point-in-time restore once the originals are deleted:
- the set uuid is unique in the catalog;
- set rows are deleted with their original object.

The index becomes unique per copy job.

**Interrupted imports.** An aborted import seals its packs, so a retry finds the chunks again. But the next GC deletes
those packs, because no manifest refers to them. Automatic GC of a target that has interrupted copies is therefore
postponed for a while.

**Tape sessions.** They never set the session's job id, which the home timeline and the duration estimates read. This
is checked and fixed alongside.
