---
audience: [everyone]
group: back-up
order: 50
---
# History and sessions

Every run of something is a [session](glossary.md#session): a backup, a restore, a copy, a maintenance run, a tape job or
a library action. **History** lists them all with their figures and their log. Every global role can read it, from
Read-only up. With roles on object groups only, you see the sessions you started and those of your groups' VMs and
computers. A SQL publisher opens the sessions of their publishes and exports from **SQL Server**.

## Find a session

Open **History**. It lists the sessions, newest first, and updates them while they run.

![The History page: every session with its state, start, duration, the data it processed and transferred, and its data path in one line](images/history.png)

- **Search** finds sessions by their name.
- **State** shows **All**, **Failed or warning**, only **Failed**, or only **Running** sessions.
- **Type** shows one kind of session (see [Session types](#session-types)).

The list shows 50 sessions at a time; the button below it shows the next 50. It loads the newest 200 sessions; to go
further back, select **Load older sessions**.

Each row shows:
- the session's name, its kind and its time, and for sessions with a [data path](#the-data-path) its main route, the
  average rate from the source and the bottleneck;
- its **State**, when it **Started** and its **Duration**;
- **Processed**, **Read**, **Transferred**, **Rate**, **Dedupe** and **Compression** (see
  [What the figures mean](#what-the-figures-mean)).

On a narrow screen the less important columns are hidden. Select a session's name to open it.

## Session types

| Type | What it is |
|---|---|
| **Backup** | A run of a backup job. Backups of Kubernetes namespaces show as "Namespace backup". |
| **Restore** | The restore of an entire VM ("VM restore") or of a Kubernetes namespace or cluster ("Namespace restore"). |
| **File restore** | Files and folders written back into a VM, a PVC or onto a share. |
| **SQL restore**, **SQL publish**, **SQL export** | A SQL Server database restored, published for a while, or exported as a .bak file. |
| **SQL Server backups** | The log and full backups of one job on one day. Every run of the day adds to it. |
| **Instant recovery** | A VM that runs from a restore point. |
| **AD explore**, **AD restore** | An Active Directory database opened for browsing, and objects restored from it. |
| **Maintenance** | Repository work after retention and deletes. |
| **Move between extents** | Restore point chains moved within a scale-out repository. |
| **Backup copy** | A run of a backup copy job. |
| **Backup to tape**, **Restore from tape** | A run of a tape job, and a copy brought back from tape. |
| **Tape library** | A library action: load, unload, import, export, inventory, scan or catalog rebuild. |

Agent installations and open file browsers are sessions too; they show under **All**.

A session is **Queued**, **Running** or **Stopping**, and when it ends **Succeeded**, **Warning**, **Failed** or
**Stopped**. **Warning** means it finished, but something needs a look: the log says what.

## Read a session

The head of a session names its kind, who or what started it, when, and how long it took, with a short summary when it
is done. Below it:

![A backup session: duration, rates, what was read and stored, deduplication and compression, the bottleneck, the throughput chart and the data path](images/session.png)

- The progress bar, while the session runs.
- The figures of the session. A backup shows **Duration**, **Processing rate**, **Processed**, **Read**,
  **Transferred**, **Dedupe**, **Compression** and **Bottleneck**. A VM restore shows **Duration**, **Restore rate**,
  **Restored** and **Transferred**. A move between extents shows **Chains**, **Copied** and **Copy rate**. A tape library
  action has no figures, only its log.
- **Throughput:** a chart of the rates over the run time (see [The throughput chart](#the-throughput-chart)).
- **Processed data:** a bar that splits what was processed into unchanged, empty, already stored and new data.
- **Data path:** which way the data took (see [The data path](#the-data-path)).
- **Disks:** every disk (or volume) with its mode, transport, figures and bottleneck. A full read is marked with `*`;
  hover over it for the reason, for example reset change tracking.
- **Objects:** each VM, computer or namespace of the session with its state, progress and figures, and its error if it
  failed.
- **Log:** every line of the session with its time. Warnings and errors stand out.

A run of a backup or copy job shows **Run n of m** in its head: the arrows open the job's run before and after it, and
**Edit job** opens the job (**Job settings** without the Administrator role). A day of a job's SQL Server backups
counts days the same way. Opened from **Backup Jobs**, the back arrow leads there.

The figures are kept with the session. Each disk also writes a summary line to the log.

## What the figures mean

| Figure | Meaning |
|---|---|
| **Processed** | The part of the disks that was dealt with. It splits into the four parts below, which add up to Processed. |
| Unchanged | Not read, because change tracking reports no change since the previous restore point. |
| Empty | All-zero data. It is not stored. |
| Already stored | Data that already was in the repository, from this backup, an earlier one or another VM. |
| New | New data, before compression. |
| **Read** | Bytes received from the source. With change tracking only the changed data. |
| **Transferred** | Bytes written to the repository, after compression. |
| **Processing rate** | Processed divided by the transfer time. For the whole session, its run time is used instead. |
| **Dedupe** | (Already stored + New) ÷ New. |
| **Compression** | New ÷ Transferred. |
| **Bottleneck** | The busiest stage and the share of time it was busy: "source" is reading from the source, "processing" is hashing and compressing, "target" is writing to the repository. |

## The throughput chart

**Throughput** shows the session's rates over its run time:
- **Read** and **Transferred** for a backup;
- **Restored** and **Sent to the host** for a VM restore;
- **Copied** for a move between extents.

While the session runs, the chart grows every 10 seconds and its header shows the current rate. Afterwards it shows the
average and the peak. Hover over the chart to see both rates at a moment; **As a table** lists every point. A quiet
stretch without progress, such as the snapshot of the next VM, is drawn flat at its average. A long session is drawn in
wider steps.

## The data path

**Data path** shows the way a session's data took: the sources it read, the backup proxies, the backup server, the
repositories (directories, extents, S3 buckets) and tape drives, and the hops between them. Each hop names its
transport, for example `hotadd`, `nbd`, `agent`, `mover`, `s3` or `tape`.

Choose a view:
- **Collapsed:** each route as one line of machines and hops. A bar under each machine shows how busy it was; the hops
  move while data flows. Hover over a machine or a hop for its numbers.
- **Stages:** the machines in columns from the source to the target, with a table of every hop.
- **Networks:** the same, sorted into the networks (IP subnets) the hops use, with the network interface at each end. A
  subnet that lies inside a wider one of the same view counts as that network: a server set up with 192.0.2.0/24 and a
  proxy set up with 192.0.2.128/25 share one band. A computer shows the network cards its agent reported.

For each hop:
- **Ø since start:** the bytes it carried, divided by the time it carried data. A hop that served one VM of six is not
  averaged over the whole session.
- **Ø last 15 min:** the average of the last 15 minutes.
- **Moved:** the bytes it carried. Read hops count what was read from the source; the hops after them count what was
  written (stored after compression, sent by a copy, written to tape or to a restore target).
- **Busy** and **Link use:** how busy the stage was, and the average rate against the slower end's link speed.

A stage or a link that is busy 85 % of the time or more is the bottleneck. The head of the card names it, or says that
there is no bottleneck. Metadata between proxies and the backup server (indexes, plans, status) is shown, but not
measured. While the session runs, the numbers are updated every 30 seconds. There are no per-second values.

Backups (also from storage snapshots, of computers and of Kubernetes namespaces), backup copies, moves between extents,
tape jobs and VM restores show their data path. When a route was refused and the session fell back to another one, only
the route it took is shown. The **Networks** view needs the network interfaces of both ends. A hop within one machine has
none: a repository on a proxy's own disk stands beside that proxy, in its network.

An administrator can turn the numbers off under **Administration → Settings**, tab **Sessions**: turn off **Recorded**
under **Data path numbers**. Sessions that start after that show their path without numbers.

## Stop a session

While a session is queued or running, **Stop** ends it. The console does not ask again; the session shows **Stopping**
until it has finished what it must clean up.

- Backups, copies, maintenance and tape jobs need the Operator role.
- Restores of every kind, file restores, instant recoveries and Active Directory sessions need the Restore operator role.
- With a role on an object group, you can stop the sessions of your groups' VMs and the ones you started.
- A SQL publisher can stop the publishes and exports they started. A publish session has **Unpublish** instead of
  **Stop** (see [Publishing SQL Server databases](sql-publishing.md)).

A **SQL Server backups** session cannot be stopped; it belongs to the job's schedule.

## SQL Server backups sessions

A **SQL Server backups** session collects the log and full backups of one job on one day. It shows:
- **Log backups**, **Full backups**, **Backed up** and, for today, **RPO now**: the age of the oldest last log backup;
- **Databases**, with each database's recovery model, log chain and last backups (**All databases** opens the list of
  every database);
- **Runs**: every run of the day. Select a run to see its lines per VM.

Its log shows the warnings and the last run. **Show all** shows every line, **Warnings and last run only** goes back.
With a role on an object group, you see the session's VMs and log, but not the day's figures.

How log backups work is in [SQL Server databases](sql-server.md).
