---
audience: [administrator]
group: start
order: 20
---
# Getting started

These steps take a new installation to its first backup and its first restore. You need the Administrator role.

1. **Install the server** and open the console. At the first start the console asks for the setup token and creates
   the first administrator. See [Installation](installation.md).
2. **Add a repository** where the backups go: **Backup Infrastructure → Repositories**, **Add repository**. See
   [Repositories](repositories.md).
3. **Connect a source**: an XCP-ng pool, a vCenter or a Hyper-V host or cluster under **Sources → Virtualization**, a
   Kubernetes cluster under **Sources → Kubernetes Clusters**, or physical computers under **Sources → Computers**. See
   [XCP-ng and XenServer pools](xcp-ng-pools.md), [VMware vSphere](vsphere.md), [Microsoft Hyper-V](hyper-v.md),
   [Kubernetes clusters](kubernetes.md) and [Physical computers](computers.md).
4. **Store credentials** if backups should be application-consistent or SQL Server logs backed up:
   **Administration → Credentials**. See [Credentials](credentials.md) and [Guest agents](guest-agents.md). You can
   skip this step and add it later.
5. **Create a backup job**: **Backup Jobs**, **New job**. See
   [Create a backup job](backup-jobs.md#create-a-backup-job).
6. **Run the job** with its play button and watch its session. See [Run a job now](backup-jobs.md#run-a-job-now) and
   [History and sessions](history.md).
7. **Test a restore**: restore a few files or a whole VM as a new VM under **Backups & Restore**. A backup you have
   never restored is not proven. See [Restore](restore.md).
8. **Add users** and give them roles, or connect Active Directory or an identity provider:
   **Administration → Users & Roles**. See [Users, roles and sign-in](users-and-roles.md).
9. **Back up the server's key ring.** It protects the stored passwords; without it you must enter every password again
   after a loss of the server. See [The backup server itself](server.md).

Then let the jobs run on their schedules. **Home** shows what needs attention.
