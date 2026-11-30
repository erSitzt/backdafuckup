---
audience: [sql-publisher]
group: sql-publishing
order: 10
---
# Publishing SQL Server databases

This chapter is for SQL publishers, for example developers who need a database as it was at some time on a test
instance. You [publish](glossary.md#publish) a database from its backup onto an instance of your object group for a few
hours, work with it, and unpublish it again. Nothing is copied, and your changes are discarded when you unpublish. You
can also export a database as a .bak file and download full backups. Nothing you do changes a production database.

You need:
- the SQL publisher role on an object group. An administrator gives it to you, or you get it through your sign-in (see
  [Users, roles and sign-in](users-and-roles.md)). The group holds the VMs or SQL Server instances you may publish onto.
- the backdafuckup agent in those VMs (an administrator installs it);
- an account for SQL Server in the list of accounts, with `dbcreator` or `sysadmin` on the target instance. An
  administrator adds it under **Administration → Credentials**; you only see its name.

Restore operators can publish and export too; they find the same buttons when they restore databases (see
[SQL Server databases](sql-server.md)).

## What you see

If SQL publisher is your only role, the menu shows **SQL Server**, **API Tokens**, **Help** and **About**, and the start
page is **SQL Server databases**. You see every database of the catalog with all its backups, and your own sessions.

A database is in the catalog once its VM was backed up with guest processing (VSS or the
[SQL Server snapshot](glossary.md#sql-server-snapshot)), or once its job backs up its transaction logs. If a database
you need is missing, ask an administrator.

## Publish a database

1. Open **SQL Server**.
2. Find the database: type part of the VM, instance or database name into **Filter (VM, instance, database)**.
3. Select the row of the database. Its page opens.
4. Under **Restore to a point in time**, choose the time the database should have. The latest is chosen first. Drag the
   slider, use the buttons beside the chosen time, or type the **Exact time** and select
   **Use**.
5. Select **Publish**.
6. Choose the **Target VM**. The list shows the VMs of your groups whose agent can publish.
7. Choose the **Account**.
8. Select **Connect**. The agent logs on with the account and lists the instances you may use.
9. Choose the **Instance**.
10. Check the **Database name**. It must not exist on the instance; `_published` is added to the original name.
11. Choose **Unpublish automatically after**: 1, 2, 4, 8, 24 or 72 hours.
12. Read the messages below the fields. Red ones must be fixed before you can publish.
13. Select **Publish**.

The session page opens. Once the database is attached, connect to the instance with SQL Server Management Studio or your
application as usual, and open the database under the name you chose. The dialog named the host and its address.

> [!TIP]
> If **Publish** is greyed out, the chosen time starts from a full backup, not from a backup of the VM. Hover over the
> button: it names the times you can publish. Choose a time there; the buttons beside the chosen time jump from backup
> to backup.

## Work with the published database

- You can read and change the database. Changes go to a temporary overlay in the VM and are discarded when it is
  unpublished. The backup is never changed.
- The account that attached the database is its owner. TRUSTWORTHY and Service Broker are off.
- With an account that has only `dbcreator`, the database is attached but the account cannot open it. The session log
  names the `ALTER AUTHORIZATION` a sysadmin runs to give it to the account; or publish with an account that is
  `sysadmin`.
- Database users whose login does not exist on the instance are listed in the session log, with the
  `ALTER USER … WITH LOGIN` that fixes them.
- While the database is published, the agent in that VM does no other restore work.

## Unpublish

1. Open **SQL Server**. **My publishes** at the top lists your databases that are attached now.
2. Select **Unpublish** in the row of the database.

You can also select **Unpublish** on the session page. When the time you chose runs out, the database is unpublished
automatically. Unpublishing removes the database from the instance and the backup's volumes from the VM; changes made to
the database are gone.

## Export a .bak file

A .bak file is a native SQL Server backup of the database. Restore it anywhere with `RESTORE DATABASE`.

1. Open **SQL Server**.
2. Select the row of the database.
3. Under **Restore to a point in time**, choose the time. The file holds the state of the backup the chosen time starts
   from, without the log backups after it.
4. Select **Export .bak**.
5. Choose the **Target VM**.
6. Choose an **Account** that is `sysadmin`.
7. Select **Connect**.
8. Choose the **Instance**: one of the same or a newer SQL Server version.
9. Select **Export**.
10. Wait on the session page until the session has finished. The database is published there for a moment, backed up,
    checked and unpublished again.
11. Select **Download .bak**.

The file stays on the backup server for 24 hours. When you restore it:
- Give the database its name and new file paths: the files inside have the paths of the temporary publish.
  `RESTORE FILELISTONLY` lists them; use `WITH MOVE`, or "Relocate all files to folder" in SQL Server Management Studio.
- Inside, the database is named `<name>_bdfu_export` if the instance you chose had a database of that name already.
- A newer instance upgrades the database: the .bak then restores only on that version or newer ones.

## Download a full backup

The page of a database lists under **Full backups (.bak)** the full backups the agent took. Select **Download** to get
one straight from the backup.

## What you cannot do

- Restore a database or overwrite one: those buttons are greyed out for you.
- Publish onto an instance outside your groups. The message names your groups.
- Stop other people's sessions.
- Browse files of a backup.

If a VM or instance you need is not offered, ask an administrator to add it to your group under
**Administration → Users & Roles**, **Object groups**.

Every publish, export and download is recorded in the audit log.
