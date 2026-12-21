---
audience: [administrator, operator]
group: back-up
order: 20
---
# Backup jobs

A [backup job](glossary.md#backup-job) says what is backed up, where to and when: VMs of one pool, vCenter or Hyper-V
host or cluster, namespaces of one Kubernetes cluster, or computers; a repository; and a schedule. Administrators create
and change jobs. Operators run them, pause them and watch their sessions.

![Backup Jobs: the jobs of a pool, a vCenter and a Kubernetes cluster with their schedules and results, and below them the copy and tape jobs](images/jobs.png)

You need:
- a source: a pool, vCenter or Hyper-V host or cluster (see [XCP-ng and XenServer pools](xcp-ng-pools.md),
  [VMware vSphere](vsphere.md) and [Microsoft Hyper-V](hyper-v.md)), a Kubernetes cluster (see
  [Kubernetes clusters](kubernetes.md)), or computers with the agent (see [Physical computers](computers.md));
- a repository under **Backup Infrastructure → Repositories** (see [Repositories](repositories.md)).

This chapter describes jobs for VMs and computers. The steps that differ for Kubernetes namespaces are in
[Kubernetes clusters](kubernetes.md).

## Create a backup job

You need the Administrator role.

1. Open **Backup Jobs** and select **New job**.
2. In the step **Name**, name the job and choose what it backs up (see
   [The name and what the job backs up](#the-name-and-what-the-job-backs-up)). Select **Next**.
3. Select the VMs or computers (see [Virtual machines](#virtual-machines) or [Computers](#computers)). Select **Next**.
4. In the step **Storage and processing**, choose the repository and how long restore points are kept, and check the
   sections below them (see [Storage and processing](#storage-and-processing)). Select **Next**.
5. Choose when the job runs (see [Schedule](#schedule)). Select **Next**.
6. In the step **Summary**, check the settings. Leave **Job enabled** on, and select **Create job**.

The dots at the top of the editor show the steps and, under each, what you chose there. Select a dot to move to its
step. Moving forward checks every step in between: a missing name, no VM selected, no repository or a time that is not
`HH:mm` stops at that step with a message. Nothing is saved before **Create job**; **Cancel** leaves without saving.

The first run of a job is a full backup. Later runs are [incremental](glossary.md#incremental); every restore point is
still complete on its own.

### The name and what the job backs up

- **Name:** how the job appears in lists, sessions and notifications.
- **Description:** optional; what the job is for, or whom to ask about it.
- **What the job backs up:** **Virtual machines**, **Kubernetes namespaces** or **Computers**.

> [!NOTE]
> A saved job keeps what it backs up. For another kind, create a new job.

### Virtual machines

1. Choose the **Pool, vCenter or Hyper-V**. A job backs up VMs of one pool, vCenter or Hyper-V host or cluster.
2. Select the VMs. **Filter VMs** narrows the list. The list shows each VM's power state and its disks with their size.
   **Selected (N)** at the top switches to the chosen VMs in the order the job starts them (see [Start order](#start-order)),
   with the **Settings** of each VM (see [Settings per VM](#settings-per-vm)).
3. On XCP-ng, turn on **With memory** for a selected VM to take its snapshot with RAM. The VM pauses during the snapshot,
   gets no guest processing, and every restore point holds its RAM; see
   [Snapshots with memory](xcp-ng-pools.md#snapshots-with-memory). vSphere and Hyper-V VMs have no such switch.

![The job editor at its second step: the pool's VMs, four of them chosen for the job](images/job-editor.png)

The list shows the VMs as of the pool's last scan. After you create VMs, rescan the pool (see
[Rescan a pool](xcp-ng-pools.md#rescan-a-pool)).

A VM of the job that the scan no longer finds, because it was deleted or moved out of what the connection sees, stays
in the job. A warning above the list names it, and it is marked **not in** followed by the source's name. **Remove from
the job** in the warning removes all such VMs; the **×** of a row in the **Selected** view removes that one. The same
holds for namespaces and computers.

### Start order

**Selected (N)** above the list shows the chosen VMs, namespaces or computers in the order the job starts them. Move one
earlier or later with the arrows; newly chosen ones go to the end. When fewer can run at once than are chosen (**VMs
processed in parallel**), a free place goes to the next one in the list. It is the order they start in: a VM further down
can finish first.

### Settings per VM

**Settings** in the **Selected** view opens what differs from the job for one VM. Every field starts as in the job, and
only what you change is kept. The list shows it as chips, for example *Fails if not frozen* or *Logs every 15 min*, and
**Reset to the job** removes it. Only VMs have settings of their own; namespaces and computers follow their job.

- **Guest processing:**
  - **Guest processing:** off for this VM. The job's switch turns guest processing on for all its VMs, so a VM cannot
    turn it on when the job has it off.
  - **If the guest cannot be frozen**, **Method**, **Install the agent where it is missing, with**, **SQL Server account**
    and **SQL Server backup type:** as for the job (see [Guest processing](#guest-processing)), for this VM only.
- **SQL Server:**
  - **Log backups:** on or off for this VM. On also works when the job has them off; the job's schedules for full and
    system database backups apply then. The log backups of a VM run in one job only.
  - **Every:** this VM's own interval.
  - **Databases the log backups leave out:** in addition to the job's. The list shows the VM's databases once a backup
    has found them; the job's own are checked and greyed out.
- **Disks:** which disks of this VM the backup reads. The job has no setting of its own for this.
  - **All disks:** the default.
  - **Only the system disk:** the disk the VM boots from, marked *System disk*. On vSphere this is the disk in slot
    `scsi0:0`, otherwise the first disk; on Hyper-V the first disk by controller and slot. On XCP-ng it is the first
    disk (device 0) of a VM in HVM mode, which is how Windows and most Linux VMs run; only a PV VM boots from the disk
    marked bootable.
  - **Leave out selected disks:** tick the disks to leave out. The list comes from the pool, vCenter or Hyper-V host
    when you open the tab. A disk added to the VM later is backed up. Disks that no backup reads (marked `[NOBAK]`,
    independent disks, pass-through disks on Hyper-V) cannot be ticked.

  A restore creates the disks left out empty, so what is on them is not in the restore point. If you leave out the system
  disk, the dialog warns: the restored VM does not start. On vSphere and Hyper-V, the disks left out stay in the VM's
  snapshot or checkpoint while the backup runs, but they are not read. A disk you take in again is read in full at the
  next backup. When a restore replaces the VM at its original location, the job leaves out the restored VM's disks in
  the same slots. A disk the list names but the VM no longer has is ignored, and the session log warns about it.

Under **Guest processing** and **SQL Server backups (log chain)**, a note names the VMs with settings of their own there.
Saving refuses settings that cannot work and names the VM, for example SQL Server backups without an account. Each
backup's session log has a line for every VM with settings of its own.

### Computers

Select the computers. **Filter computers** narrows the list, which shows each computer's operating system and the state
of its agent. A computer is listed once its agent has registered (see [Physical computers](computers.md)).

### Storage and processing

- **Backup repository:** where the restore points go. The list shows each repository's free space. For a scale-out
  repository, choose the scale-out repository itself; it places each VM on one of its extents.
- **Restore points to keep:** how many restore points of each VM or computer the job keeps. Older ones are deleted after
  each run.
- **Keep longer:** **Weekly**, **Monthly** and **Yearly** keep additional restore points for longer (see
  [Retention](#retention)).

For VMs, three sections follow; each shows a summary of its settings in its title:
- [Transport and performance](#transport-and-performance): how the disks are read, how many at a time, retries, backup
  proxies and backup from storage snapshots;
- [Guest processing](#guest-processing): application-consistent backups through the agent;
- [SQL Server backups (log chain)](#sql-server-backups-log-chain): log backups of SQL Server databases between the image
  backups.

**Guest processing** and **SQL Server backups (log chain)** show **On** or **Off**. For computers, the settings of
[Computer jobs](#computer-jobs) take their place.

### Retention

The [retention](glossary.md#retention) of a job counts for each VM or computer on its own:
- The newest restore points, as many as **Restore points to keep**, always stay.
- **Weekly:** besides them, the newest restore point of each of that many recent weeks stays. Weeks start on Monday.
- **Monthly** and **Yearly:** the same for months and years.
- 0 keeps none of that kind. The current week, month and year count. A week without a restore point does not count, so a
  missed week does not cost a weekly point.
- Weeks, months and years are counted in the time zone of the job's schedule.

For example, a daily job with 14 restore points, 4 weekly and 12 monthly keeps the last two weeks of daily points, and
besides them the newest point of each of the last 4 weeks and of the last 12 months.

SQL Server log backups reach back only to the oldest of the newest restore points. A weekly, monthly or yearly point
keeps its databases as they were in its snapshot.

### Transport and performance

For XCP-ng pools:
- **Disk transport:** **Automatic (NBD, otherwise HTTP export)**, **NBD only** or **HTTP export only** (see
  [Disk transport](xcp-ng-pools.md#disk-transport)).
- **VMs in parallel:** how many VMs the job backs up at the same time. Default 2.
- **Disks per VM in parallel:** how many disks of one VM are read at the same time. Each disk is its own stream. Default 2.
- **NBD connections per disk:** default 4. Keep VMs × disks × connections at 16 or below, the number of NBD connections
  XCP-ng allows.
- **Retries for failed VMs:** how often the session tries the failed VMs again, after a short wait. Default 2.

Parallel streams speed up the HTTP export, which is limited per stream, until the network is full: on a 1 Gbit/s link
about two streams already reach the line rate.

For vCenters, the disks are read through a backup proxy (see [VMware vSphere](vsphere.md)):
- **VMs in parallel**, **Disks per VM in parallel** and **Retries for failed VMs** as above, and **Connections per
  disk**.
- **Backup proxies:** **Automatic** (none chosen) uses any proxy that sees the VM's datastores, the one that holds the
  job's repository first. Chosen proxies: only those read the disks. See
  [How a job chooses its proxy](vsphere.md#how-a-job-chooses-its-proxy).

For Hyper-V hosts and clusters, the [host agent](glossary.md#host-agent) on the host that runs the VM reads the disks
from its [recovery checkpoint](glossary.md#recovery-checkpoint). With [RCT](glossary.md#rct), later backups read only
the blocks changed since the previous one (see [What a Hyper-V backup does](hyper-v.md#what-a-hyper-v-backup-does)):
- **VMs in parallel**, **Disks per VM in parallel** and **Retries for failed VMs** as above.
- There is no transport or backup proxy to choose, and no backup from storage snapshots. The section's title says
  "Read by the host agents".

For XCP-ng pools and vCenters:
- **Backup from storage snapshots:** VMs whose disks lie on turned-on volumes of a storage system are read
  from a snapshot of the array. With it come **Limit VMs per array snapshot to** and **Failover to standard backup**. See
  [Turn it on in a job](storage-snapshots.md#turn-it-on-in-a-job).

### Guest processing

Turn on **Application-consistent backups through the backdafuckup agent** for
[application-consistent](glossary.md#application-consistent) backups of Windows VMs. Without it, backups are
[crash-consistent](glossary.md#crash-consistent), like after a power failure. How it works and what the agent needs:
[Guest agents](guest-agents.md).

- **Method:**
  - **VSS for every VM:** all VSS-aware applications (SQL Server, Active Directory, Exchange, files). Windows holds the
    writes for at most 10 seconds; if the snapshot takes longer, the backup is crash-consistent.
  - **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs:** in VMs with SQL Server 2022 or later, the
    agent suspends the writes of the databases until the snapshot is taken, without the 10-second limit. All other VMs
    use VSS.
    See [The SQL Server snapshot](guest-agents.md#the-sql-server-snapshot).
- **SQL Server account** (SQL Server snapshot only): a Windows account or SQL Server login that is `sysadmin` on the
  instances (see [Credentials](credentials.md)).
- **SQL Server backup type** (SQL Server snapshot only): **Full backup (in the backup chain)** or **Copy-only backup
  (outside the backup chain)** (see [SQL Server backup type](guest-agents.md#sql-server-backup-type)).
- **If the guest cannot be frozen:** **Back up crash-consistently and warn** (the default) or **Fail the VM**. A failed VM
  is tried again with the job's retries.
- **Install the agent where it is missing, with:** a Windows administrator account; the job installs the agent over SMB
  during the run. Leave it empty to install agents yourself.

In vSphere VMs without the agent, VMware Tools quiesce the snapshot instead: VSS in Windows, frozen file systems in Linux
(only file-system-consistent). VMs with **With memory** get no guest processing. A VM can differ from these settings, or
turn guest processing off: see [Settings per VM](#settings-per-vm).

On Hyper-V, guest processing works in one of two ways (see
[What a Hyper-V backup does](hyper-v.md#what-a-hyper-v-backup-does)):
- **With the backdafuckup agent in the VM:** the agent runs VSS in the guest, with SQL Server and Active Directory as on
  the other platforms, and Hyper-V takes the checkpoint while the guest is frozen. Hyper-V's own VSS is not used then.
- **Without the agent:** the integration service **Backup (volume shadow copy)** in the guest runs VSS, and the
  checkpoint is application-consistent. If it is missing or fails, the checkpoint is taken crash-consistent and the
  session warns, or the VM fails with **Fail the VM**.

With guest processing off, Hyper-V checkpoints are crash-consistent; the integration service is not used. With it on,
the section's title adds "Hyper-V integration services without the agent".

### SQL Server backups (log chain)

Turn on **Log, full and system database backups through the agent in the VMs** to back up the transaction logs of the
SQL Server databases in the job's VMs. Databases can then be restored to any second (see
[SQL Server databases](sql-server.md)). The agent backs up the logs of every database in FULL or BULK_LOGGED recovery,
sends the files to the repository and deletes them in the VM afterwards.

> [!IMPORTANT]
> Exactly one tool may take log backups of a database. Turn off the log backups of maintenance plans, Ola Hallengren
> jobs and other backup products, including the log truncation of other image backup products. Their full backups do no
> harm as long as they are copy-only. The session warns about backups of other tools.

The settings:
- **SQL Server account:** a Windows account or SQL Server login that is `sysadmin` on the instances. With the SQL Server
  snapshot as guest processing method, the account chosen there is used.
- **Log backups:** **Every** 5, 15, 30 or 60 minutes, or **Longer (minutes)** from 60 to 1440. The interval is the most
  data a restore can lose. The runs start at fixed times from midnight in the job's time zone: every 15 minutes means
  :00, :15, :30 and :45.
- **Full backups of the databases:** a native full backup (verified) on a **Schedule**: **Never**, **Daily** or **On
  selected weekdays**, at a **Time (HH:mm)**. It is the base of the log chain where there is no SQL Server snapshot: SQL
  Server before 2022, or VSS as method. Restores need the newest full backup before the point in time and every log
  backup after it.
  - **Also for databases whose base is the SQL Server snapshot of the image backup:** take the full backups for every
    database.
  - **Start a missing or broken log chain with a full backup at once** (on by default): for new databases, after a switch
    to SIMPLE recovery and back, or after another tool's log backup. Without it, the chain starts again only with the
    next scheduled full or image backup.
- **System databases (master, msdb, model):** **Full backups** on their own schedule, daily by default.
- **Databases and files:** **Leave out databases**, and the **Folder in the VM for the backup files
  until they are sent**. Empty: a subfolder `backdafuckup` in the instance's backup folder. SQL Server's service must be
  able to write there.

Log backups run on their interval, independent of the job's schedule. **Backup Jobs** lists them under **SQL Server
backups** with the next log, full and system backup of each VM. All runs of a day form one session.

What is backed up and what is not:
- Databases in SIMPLE recovery get no log backups; they restore only to the times of their full backups.
- Database snapshots, read-only, offline and restoring databases, and availability group replicas are left out.
- If the backup server is unreachable, the log backups pause and the log grows in the VM. Files whose upload failed wait
  in the VM and are sent first with the next run.
- There are no differential backups, and no support for availability groups or failover cluster instances.

### Computer jobs

For a job that backs up computers, the step **Storage and processing** has these settings instead of the three sections.

**What is backed up:**
- **The whole computer: every fixed disk as an image**, the default. A restore point holds every fixed disk; you restore
  it as files or as a VM.
- **Folders, file by file, restored as files**. Then choose and enter:
  - **Known folders of every user profile, wherever it keeps them (also when moved to OneDrive):** Desktop, Documents,
    Pictures, Downloads, Music, Videos and Favorites. New jobs start with Desktop, Documents and Pictures. The agent
    finds each one in every profile on the computer, also where OneDrive or a policy moved it (see
    [Known folders and OneDrive](computers.md#known-folders-and-onedrive)).
  - **Further folders, one per line:** absolute paths on each computer, for example `D:\Data`. A folder that a
    computer does not have is left out with a warning. A folder job needs a known folder or a folder.
  - **Leave out, one per line:** names or path ends, with the wildcards `*` and `?`, for example `*.tmp`, or
    `AppData\Local\Temp` for that folder in every profile.
  - **Always read, one per line:** files read on every run, even when they look unchanged; masks as under **Leave
    out**. New jobs start with `*.ost`, `*.pst`, `*.sqlite` and `*.db`. The loaded registry hives are read every run
    anyway (see [How changes are found](computers.md#how-changes-are-found)).
  - **Read every file every (days):** 7 by default; a run reads every file once in that many days. 0: never.

**On the computers:**
- **VSS copy-only:** on by default. Off makes it a full
  VSS backup, so that writers such as SQL Server and Exchange record it.
- **Leave out USB disks:** on by default.
- **Read at background priority, so the user keeps working undisturbed** on by default.
- **Back up a computer that was off as soon as it is online, until the next run** on by default (see
  [Computers that are off](computers.md#computers-that-are-off)).
- **Upload limit per computer (Mbit/s)**: how much each computer may send; 0 sends at full speed.
- **Wait for a computer that is off (minutes):** how long a run waits for a computer to come online. Default 10.
- **Computers in parallel:** default 2.
- **Retries:** default 2.

Computer backups take their VSS shadow copies with all writers, so they need no guest processing. How a run works:
[How a run works](computers.md#how-a-run-works).

### Schedule

Choose one:
- **Run manually:** the job runs only when someone starts it under **Backup Jobs** or through the API.
- **Daily:** every day at the **Time (HH:mm)**.
- **On selected weekdays:** choose the **Weekdays** (Monday to Friday are preselected) and the **Time (HH:mm)**.

**Time zone** is the time zone of the schedule, as an IANA name such as `America/New_York`.
Check it: it also counts for the weekly, monthly and yearly restore points and for the times of SQL Server log backups.
New jobs run daily at 22:00.

### Summary

The summary shows the job, what it backs up in its start order, the settings of VMs that differ from the job, the storage
and retention, and the consistency and SQL Server settings. Check them, then:
- **Job enabled:** on by default. A job that is not enabled is saved but does not run on its schedule.
- Select **Create job** (or **Save job** for a job you changed).

> [!NOTE]
> On XCP-ng and vSphere, the first backup turns on change tracking on the VMs' disks. While it is on, an XCP-ng disk
> cannot be moved to other storage while its VM runs (see
> [Changed block tracking (CBT)](xcp-ng-pools.md#changed-block-tracking-cbt)). On Hyper-V, each backup turns its
> checkpoint into a [reference point](glossary.md#reference-point), from which the next backup reads only the changed
> blocks.

## Run a job now

You need the Operator role, globally or on object groups that hold every VM of the job.

1. Open **Backup Jobs**.
2. Select the play button of the job (**Run now (incremental)**).

The session of the run opens. The run is incremental. You can also run a job that is disabled. A job that is already
queued or running cannot be started again.

Select a job's name to see its last run: what it backed up, what failed and its log (see
[Read a session](history.md#read-a-session)). A job that has not run yet opens its settings instead. While a job runs,
its eye button (**Open running session**) opens the session too. **Last result** and **Last run** show how the latest
run went; **History** lists every session with its log (see [History and sessions](history.md)).

### Run an active full

Select the job's fast-forward button (**Run an active full**). The job reads every disk completely instead of only what
changed ([active full](glossary.md#active-full)). Use it for a new start of a chain, for example after a disk failed or
change tracking was reset.

## Stop a running job

You need the Operator role.

1. Open the running session: the eye button of the job, or **History**.
2. Select **Stop**.

## Pause a job

You need the Operator role, globally or on object groups that hold every VM of the job.

Select the job's pause button (**Disable**). A disabled job does not run on its schedule, and its SQL Server log and
full backups pause too. The list marks it **disabled**. You can still run it by hand. The same button, now **Enable**,
starts the schedule again.

## Change a job

You need the Administrator role.

1. Open **Backup Jobs**.
2. Select the job's pencil button (**Edit**), or **Edit job** in the head of one of its sessions.
3. Change the settings; the steps are the same as when you created the job.
4. In the step **Summary**, select **Save job**.

What the job backs up (VMs, namespaces or computers) cannot be changed. Users without the Administrator role see a gear
button (**Settings**) instead of **Edit**: they can look at the settings, but not save them.

## Delete a job

You need the Administrator role.

1. Select the job's bin button (**Delete**).
2. Confirm with **Delete**.

A running job cannot be deleted; stop it first. Its restore points stay available for restores, and its SQL Server
backups stop.

## The Backup Jobs page

**Backup Jobs** lists every backup job with what it backs up, its repository, its schedule, the last result, the last
and the next run. Below the backup jobs follow, where there are any:
- **SQL Server backups:** the log, full and system database backups of the jobs' VMs, with their next runs;
- **Copy jobs:** see [Backup copy jobs](copy-jobs.md);
- **Tape jobs:** see [Tape](tape.md).

With a role on object groups only, you see the jobs that back up VMs or computers of your groups. A job that also backs
up VMs of other teams says so ("and 2 more of other teams"); you can run or pause such a job only with the global
Operator role.
