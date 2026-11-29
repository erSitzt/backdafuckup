---
audience: [everyone]
group: start
order: 30
---
# What your role can do

Your role is shown next to your name in the top bar. The console greys out what your role does not allow; hover over a
greyed-out action to see which role it needs.

## The roles

Each role includes the rights of the ones above it in this table:

| Role | May |
|---|---|
| **Read-only** | See jobs, sessions and their logs, restore points, the inventory, the infrastructure, the SQL Server and tape catalogs and instant recoveries. No restored data: no browsing of files, no directory or Kubernetes objects. |
| **Restore operator** | Every kind of restore: entire VMs, instant recovery, files, SQL Server databases, Active Directory objects, Kubernetes namespaces, from tape. Stop restore sessions. |
| **Operator** | Run things: start and pause jobs, stop sessions, verify restore points, rescan sources, test agents, handle tape. |
| **Administrator** | Change things: jobs, sources, repositories, credentials, proxies, agents, storage systems, tape setup, settings and users. Delete restore points. |

An administrator gives roles under **Administration → Users & Roles**, or through groups of Active Directory or an
identity provider. See [Users, roles and sign-in](users-and-roles.md).

## Read-only

Look around: [Home and the status wall](home.md), [History and sessions](history.md), [Inventory](inventory.md) and
**Backups & Restore**.

## Restore operator

Start with [Restore](restore.md): find a restore point and choose what to restore from it.

## Operator

Start with [Run a job now](backup-jobs.md#run-a-job-now) and [History and sessions](history.md). Failed and missed
backups are listed on **Home** under **Needs attention**.

## Administrator

Start with [Getting started](getting-started.md).

## Roles on object groups

A role can hold on some VMs, computers and SQL Server instances only: those of an object group. For example, a team
restores the VMs of its own application, and nothing else. A role on a group adds to your role: a Read-only user with
Restore operator on a group sees everything and restores the group's VMs. Without a role of your own, you see only the
group's VMs, their restore points, jobs and sessions.

Some things need a role of your own, not one on a group: restoring a computer as a VM, Kubernetes, restores from tape
and every change to the setup.

## SQL publisher

SQL publishers publish copies of SQL Server databases from backups onto test instances, for example for developers.
They see the SQL Server area only, their own sessions and their API tokens. A publish never overwrites a database. Start
with [Publishing SQL Server databases](sql-publishing.md).
