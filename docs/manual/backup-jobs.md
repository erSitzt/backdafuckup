---
audience: [administrator, operator]
group: back-up
order: 20
---
# Backup jobs

A backup job says what is backed up, where to and when. Administrators create and change jobs; operators run them,
pause them and watch their sessions.

You need:
- a source with VMs, namespaces or computers (**Sources**);
- a repository (**Backup Infrastructure → Repositories**).

## Create a backup job

You need the Administrator role.

1. Open **Backup Jobs** and select **New job**.
2. **Name:** give the job a name and, if you like, a description. Choose what it backs up: **Virtual machines**,
   **Kubernetes namespaces** or **Computers**. A saved job keeps this choice.
3. **Virtual machines** (or **Namespaces**, **Computers**): pick the pool or vCenter (or cluster), then select what the
   job backs up.
4. **Storage and processing:** choose the **Backup repository** and how many **Restore points to keep**. Older restore
   points are deleted after each run. **Weekly**, **Monthly** and **Yearly** keep additional restore points for longer.
   The sections below are optional:
   - **Transport and performance:** how many VMs and disks are read at the same time, retries, backup proxies and
     backup from storage snapshots.
   - **Guest processing:** [application-consistent](glossary.md#application-consistent) backups through the guest agent.
   - **SQL Server backups (log chain):** log backups of SQL Server databases between the image backups.
5. **Schedule:** **Run manually**, **Daily** or **On selected weekdays**, at a time in a time zone.
6. **Summary:** check the settings and select **Create job**.

The first run of a job is a full backup. Later runs are [incremental](glossary.md#incremental).

## Run a job now

You need the Operator role.

On **Backup Jobs**, select the play button of the job. It runs an incremental backup. To read every disk completely,
open the job's menu (**⋮**) and select **Run an active full** ([active full](glossary.md#active-full)).

While a job runs, the eye button opens its session.

## Pause a job

You need the Operator role.

Open the job's menu (**⋮**) and select **Disable**. A disabled job does not run on its schedule; you can still run it
by hand. **Enable** starts the schedule again.

## Change or delete a job

You need the Administrator role.

Select the job's name to change its settings; the steps are the same as when you created it. To delete a job, open its
menu (**⋮**) and select **Delete**. Its restore points stay available for restores.
