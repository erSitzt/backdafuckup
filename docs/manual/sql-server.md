---
audience: [restore-operator, operator, administrator]
group: restore
order: 50
---
# SQL Server databases

backdafuckup backs up the SQL Server databases in Windows VMs with every image backup and, if you turn it on, their
transaction logs in between. Administrators turn on the backups, operators watch the log chains, and restore operators
bring databases back: as a new database, over the original, published for a while, or as a file.

You need:
- the Windows VM backed up with guest processing, with the backdafuckup agent in the VM and the service SQL Server VSS
  Writer running (see [Guest agents](guest-agents.md));
- to restore, publish or export: the agent in the target VM and an account for SQL Server under
  **Administration → Credentials** (see [Accounts and rights](#accounts-and-rights));
- the Restore operator role to restore, or Restore operator on an object group that holds both the backed-up VM and the
  target VM.

SQL publishers publish and export through the **SQL Server** page; their steps are in
[Publishing SQL Server databases](sql-publishing.md).

## How databases get into the backups

- With each image backup: a job with guest processing records the databases of every instance in the restore point.
  Its restore points carry an SQL chip on **Restore → Backups & Restore**. With the method **VSS for every VM** the
  databases are frozen by Windows; with **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs** SQL
  Server itself takes a [SQL Server snapshot](glossary.md#sql-server-snapshot) of them.
- With SQL Server backups: a job with **SQL Server backups (log chain)** turned on backs up the transaction logs every
  few minutes, plus full backups of the databases and of the system databases. Databases can then be restored to any
  second (see [Restore to a point in time](#restore-to-a-point-in-time)).

**Restore → SQL Server** lists a database once it is in the catalog: after the first image backup with guest
processing that froze it consistently, with either method, or after the first run of SQL Server backups.

- A restore point with the SQL Server snapshot is the start of a log chain: log backups after it reach every second
  until the last one.
- A restore point with VSS restores and publishes the database as it was at its snapshot. Log backups cannot be applied
  on top of it; a job with log backups takes full backups as their start instead (see
  [Turn on log backups](#turn-on-log-backups)).
- Crash-consistent databases and the system databases stay out of the catalog. Restore them from the restore point
  ([Restore from a restore point](#restore-from-a-restore-point)) or from a full backup.

## Turn on log backups

You need the Administrator role.

1. Open **Backup Jobs** and select the job's pencil button (**Edit**).
2. Go to the step **Storage and processing**.
3. Open the section **SQL Server backups (log chain)**.
4. Switch on **Log, full and system database backups through the agent in the VMs**.
5. Choose the **SQL Server account**: a Windows account or SQL Server login that is `sysadmin` on the instances. With
   the method SQL Server snapshot in **Guest processing**, the account chosen there is used.
6. Under **Log backups**, choose **Every**: 5, 15, 30 or 60 minutes, or **Longer (minutes)** up to 1440. The interval is
   the most data a restore can lose. The runs start at fixed times from midnight in the job's time zone.
7. Under **Full backups of the databases**, choose the **Schedule** and the **Time (HH:mm)**.
8. Decide on **Also for databases whose base is the SQL Server snapshot of the image backup**. Without it, full backups
   are taken only for databases without the SQL Server snapshot (SQL Server before 2022, or the method VSS).
9. Leave **Start a missing or broken log chain with a full backup at once** on.
10. Under **System databases (master, msdb, model)**, choose when their **Full backups** run.
11. Under **Databases and files**, optionally fill in **Leave out databases** and the **Folder in the
    VM for the backup files until they are sent**.
12. Select **Save job**.

> [!IMPORTANT]
> Exactly one tool may take log backups of a database. Turn off the log backups of maintenance plans, Ola Hallengren
> jobs and other backup products, including options of other image backup products that truncate the logs. Their full
> backups do no harm as long as they are copy-only.

What is backed up:
- Databases in the recovery model FULL or BULK_LOGGED get log backups.
- Databases in SIMPLE are noted: they can be restored only to the times of their full backups.
- Left out: database snapshots, read-only, offline and restoring databases, and availability group replicas.

How far back you can go: the point-in-time window of a VM is that of its newest restore points (**Restore points to
keep** of the job). Weekly, monthly and yearly restore points do not stretch it, but keep the databases as they were in
their snapshot.

## Watch the log chains

Open **Restore → SQL Server**. The page **SQL Server databases** lists each database with its **Recovery** model, its
**Log chain**, its **Last log backup** and **Last full backup**, and the time it is **Restorable** in. The filter box
finds a VM, instance or database.

![The SQL Server page: every database with its recovery model, log chain, last log and full backup and how far it can be restored](images/sql-databases.png)

The [log chain](glossary.md#log-chain) is one of:

| Chip | Meaning |
|---|---|
| **intact** | A full backup and an unbroken chain of log backups since then. |
| **no full backup** | No base yet. The next run takes a full backup if a missing chain starts with one at once. |
| **broken** | A gap. Hover over the chip for the reason: another tool's log backup (with its time and file), a restore over the database, or a log backup the repository no longer has. |
| **no log backups** | The database is in SIMPLE recovery. Switched back to FULL, the next run takes a full backup and the chain is intact again. |
| **not checked yet** | No run has checked the chain yet, for example for a new database. |
| **restore points only** | No log backups of the database: it can be restored and published at the times of its restore points. |

The log backups of a job run in one session per day, named `SQL Server backups – <job> – <date>`, under **History**.
Each run adds to it, and the session shows the worst result of the day. It warns about:
- another tool's full or log backup (copy-only backups do not count);
- a switch from FULL to SIMPLE;
- log backups further apart than twice the interval, or the last one older than that;
- an agent that was offline or too old at a run, or restarted during one.

While the backup server is down, no log backups run. The log grows in the VM, the chain stays intact, and the next run
catches up and warns that the interval was missed.

## Restore from a restore point

1. [Find the restore point](restore.md#find-a-restore-point). Restore points with databases carry an SQL chip.
2. Select **Restore**, then **SQL Server databases**. The page opens the restore point and reads its SQL Server
   configuration.
3. Select a database in the tree on the left. The right side shows its instance, its files with their sizes, and its
   consistency.
4. Choose what to do:
   - **Restore**: copies the files into a VM and attaches them as a new database, or over the original
     ([Restore as a new database](#restore-as-a-new-database), [Overwrite the original
     database](#overwrite-the-original-database)).
   - **Publish**: attaches the database straight from the backup for a while, without copying
     ([Publish a database](#publish-a-database)).
   - **Export files**: downloads the database files ([Export the database files](#export-the-database-files)).
   - **Export .bak**: makes a native SQL Server backup file of it ([Export a .bak file](#export-a-bak-file)).

A database that cannot be restored is marked; the page lists the reasons. A crash-consistent database is recovered by
SQL Server when it is attached, like after a power failure. Select an instance in the tree to see its version, edition,
folders and service.

Select **Close** when you are done. The page also closes after some time without use.

## Choose the target

Restore, publish and export ask for the same things:

1. Choose the **Target VM**: a VM whose agent can restore or publish SQL Server databases. The original VM is proposed.
2. Choose the **Account**: a Windows account or SQL Server login from **Administration → Credentials**.
3. Select **Connect**. The agent logs on with the account and lists the instances of the VM.
4. Choose the **Instance**.

Messages below the fields check the target: whether the account has the rights it needs, whether the database name is
free, whether the instance's version can take the database, whether the volumes have room, and the size limit of SQL
Server Express. Red messages must be fixed before you can start.

## Restore as a new database

The original database stays as it is.

1. On the database, select **Restore**.
2. Select **As a new database (the original stays as it is)**.
3. Choose the target: [Choose the target](#choose-the-target).
4. Enter the **Database name**. It must not exist on the instance; if the original name is taken, `_restored` is added.
5. Choose where the files go: **The folders of the files in the backup**, **The instance's default folders**, or **Other
   folders** with a **Folder for the data files** and a **Folder for the log files**. The table below shows each file's
   new path.
6. Select **Restore**.

The agent writes the files under the new database's name, checks each one against the backup, and attaches them.
Existing files are never replaced: if a file of that name exists, the restore stops and deletes what it wrote.

## Overwrite the original database

> [!WARNING]
> Everything written to the database since the restore point is lost. The database goes offline for the swap: open
> connections are dropped and their transactions rolled back.

1. On the database, select **Restore**.
2. Select **Overwrite the original database in** *VM*. The target VM, instance and name are fixed.
3. Choose an **Account** that is `sysadmin`.
4. Select **Connect**.
5. Check the table of files: each file of the database now and in the backup.
6. Optionally tick **Keep the previous files**: they stay as `*.bdfu-replaced` beside the database's files.
7. Select **Overwrite**.
8. Confirm with **Overwrite**.

What happens:
1. The restored files are written beside the database's own and checked.
2. The database goes offline, its files are swapped for the restored ones, and it goes online again.
3. The previous files are deleted, unless you kept them.

The database itself is never dropped: its owner, users and settings stay. If it does not come online with the restored
files, it gets its own files back and goes online again.

Overwriting works only:
- for the original database: the same VM, instance and name the backup was taken of;
- if the database has exactly the files the backup has. If files were added, removed or moved since, restore it as a new
  database instead;
- with an account that is `sysadmin`, and room for the database once more until the previous files are deleted;
- not for system databases, database snapshots or databases that have them, mirrored or replicated databases,
  availability groups, and databases with FILESTREAM or full-text files.

## Publish a database

Publishing attaches a database straight from the backup to an instance, for example to take tables or rows out of it.
Nothing is copied. Changes go to a temporary overlay in the target VM and are discarded when you unpublish.

1. On the database, select **Publish**.
2. Choose the target: [Choose the target](#choose-the-target).
3. Check the **Database name**. If the original name is taken on the instance, `_published` is added.
4. Choose **Unpublish automatically after**: 1, 2, 4, 8, 24 or 72 hours.
5. Select **Publish**.

The session page opens. When the database is attached, connect to the instance as usual. To remove it earlier, select
**Unpublish** on the session page, or under **My publishes** on **Restore → SQL Server**.

While a database is published, the agent in that VM does no other restore work; restores into that VM wait.

## Export the database files

**Export files** downloads a ZIP with the database's files as they are in the backup, the primary data file first, plus
a script `<name>-attach.sql` that attaches them to an instance. No agent is involved.

## Export a .bak file

**Export .bak** makes a native SQL Server backup of the database as it is in the restore point, for restoring it
anywhere with `RESTORE DATABASE`.

1. On the database, select **Export .bak**.
2. Choose the **Target VM**. The original VM works too.
3. Choose an **Account** that is `sysadmin`.
4. Select **Connect**.
5. Choose the **Instance**: one of the same or a newer SQL Server version.
6. Optionally enter a **Folder for the .bak**. Empty: the instance's backup folder. SQL Server's service
   must be able to write there.
7. Leave **Also keep it on the backup server for 24 hours to download** on to download it later.
8. Select **Export**.

The database is published on that instance, backed up copy-only with checksums, verified, and unpublished again. When
the session has finished, **Download .bak** on the session page downloads the file for 24 hours.

What is in the file:
- It is named after the database and the time of the restore point, and never replaces an existing file.
- It is a copy-only full backup taken on the instance you chose. A newer instance upgrades the database: the .bak then
  restores only on that version or newer ones.
- Inside, the database has the name it had on that instance: `<name>_bdfu_export` if its own name was taken there.
- Its files have the paths of the temporary publish. Give new paths when you restore it, with `WITH MOVE` or in SQL
  Server Management Studio with "Relocate all files to folder" on the "Files" page.

```sql
RESTORE FILELISTONLY FROM DISK = N'D:\Backup\shop.bak';
RESTORE DATABASE [shop] FROM DISK = N'D:\Backup\shop.bak'
  WITH MOVE N'shop' TO N'D:\SQL\shop.mdf', MOVE N'shop_log' TO N'L:\Log\shop_log.ldf';
```

## Restore to a point in time

Every second between backups needs log backups ([Turn on log backups](#turn-on-log-backups)). Without them, the page
offers the times of the database's restore points.

![A database's page: the restorable time in green, the slider for the point in time and what a restore would apply](images/sql-database.png)

1. Open **Restore → SQL Server**.
2. Select the database.
3. Under **Restore to a point in time**, look at the timeline: green is restorable, orange is not covered, dark marks
   are restore points and full backups (tall) and the ends of log backups (short), and red is the chosen time.
4. Choose the time. The latest is chosen first. Drag the slider, use the buttons for the oldest point, the previous
   backup, the next backup and the latest point, or type the **Exact time** and select
   **Use**.
5. Read the line below: which restore point or full backup and how many log backups the restore uses, and the state
   it reaches.
6. Select **Restore as a new database**, **Overwrite the original**, **Publish** or **Export .bak**.
7. Fill in the dialog as described above and start it.

Keep in mind:
- Times are in the local time of your browser.
- A time in a gap moves to the nearest restorable time, and a message says so.
- **Overwrite the original** first takes a last log backup of the database if its job backs up its logs, so everything
  up to the swap stays restorable. Afterwards the log chain starts anew, and the next run takes a full backup.
- **Publish** and **Export .bak** need a restore point as the base: a time covered by a restore point with the SQL
  Server snapshot and its log backups, or the time of a restore point with VSS. For a time that starts from a full
  backup, they are greyed out, and their tooltip names the times you can publish; or restore as a new database.
- **Export .bak** contains the restore point without the log backups after it, and is kept on the backup server for
  download for 24 hours.

## Download a full backup

The page of a database lists under **Full backups (.bak)** the full backups the agent took, newest first. **Download**
downloads one straight from the repository. Restore it anywhere with `RESTORE DATABASE … FROM DISK = N'…' WITH MOVE …`;
`RESTORE FILELISTONLY` lists the files.

The system databases `master`, `msdb` and `model` are restored this way, by hand (`master` in single-user mode).

## Accounts and rights

- The account is a Windows account (`.\name` for a local account works) or a SQL Server login, stored under
  **Administration → Credentials**. The agent never stores it.
- Publish and restore as a new database need `dbcreator` or `sysadmin`. Overwrite and export .bak need `sysadmin`.
- With `dbcreator` only, the account attaches the database but cannot open it afterwards. A sysadmin gives it to the
  account with `ALTER AUTHORIZATION ON DATABASE::[name] TO [account]`; the dialog and the session log say so.

## What an attach changes

When a database is published or restored as a new database:
- the account that attaches it becomes its owner;
- TRUSTWORTHY and Service Broker are off;
- database users whose login does not exist on the target instance are listed in the session log, with the
  `ALTER USER … WITH LOGIN` that fixes them.

## If something is interrupted

- The agent restarts (service restart, crash, VM reboot): the server ends what the agent was doing at once. The files
  a restore wrote are deleted when the agent is back; an overwrite that was interrupted puts the database's own files
  back. The session says what happened.
- The backup server restarts: publishes and exports end, and the agent removes what it set up. A restore session
  fails with a summary that names the files it was writing and what to check.
- Stop: an attach, an overwrite, or the backup of an export cannot be stopped halfway. A stop lets it finish; the
  session then shows the real result.

## Limits

- System databases are not restored here: restore them with the VM, or from their full backups.
- In-Memory OLTP and FILESTREAM databases cannot be restored yet.
- Log backups: no differential backups, no availability groups or failover cluster instances.
