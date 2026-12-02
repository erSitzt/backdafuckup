---
audience: [administrator]
group: back-up
order: 12
---
# VMware vSphere

backdafuckup backs up the VMs of a vCenter Server and restores VMs into it. It reads and writes the disks through a
backup proxy: a small Linux VM in the vCenter to which each disk is attached while it is read
([HotAdd](glossary.md#hotadd)). The backup server needs no VMware software.

You need the Administrator role, and:
- vCenter Server 7.0 or later. A standalone ESXi host is not enough: snapshots, change tracking and HotAdd need vCenter.
  The license must allow the vSphere API (the free ESXi does not).
- A vCenter single sign-on (SSO) account with the privileges listed in [Accounts and permissions](permissions.md).
- At least one Linux VM in the vCenter as backup proxy, see [Set up a backup proxy](#set-up-a-backup-proxy).
- VMs with virtual hardware version 7 or later, for change tracking. VMware Tools in the VMs for guest processing
  without the agent, for installing the agent through the Tools, and for the guests' addresses.
- Network paths from the backup server to the vCenter and the ESXi hosts, and from the proxy to the backup server. The
  ports are listed in [Requirements and network ports](requirements.md).

## Add a vCenter

1. Open **Sources → Virtualization** and select **Add pool or vCenter**.
2. Select **VMware vCenter**.
3. Enter the **Host name or IP address** of the vCenter Server, for example `vcenter01.example.com`. Keep **Port** 443.
4. Select **Next**. backdafuckup connects and shows the vCenter's certificate.
5. Compare the **Certificate SHA-256** with the one your browser shows for the vSphere Client, or with the output of this
   command on the vCenter appliance:

   ```bash
   openssl x509 -in /etc/vmware-vpx/ssl/rui.crt -noout -fingerprint -sha256
   ```

6. If both match, select **Trust certificate**.
7. Check the **Display name**; the address is suggested.
8. Enter the SSO user with its domain, for example `backup@example.local`, and its **Password**.
9. Select **Connect and add**.

backdafuckup takes the certificates of the ESXi hosts from the vCenter. It uses them only to copy the agent into guests
through VMware Tools. Expand the vCenter under **Sources → Virtualization** to see every trusted certificate.

**Rescan** and **Remove** work as for a pool: see [Rescan a pool](xcp-ng-pools.md#rescan-a-pool) and
[Remove a pool](xcp-ng-pools.md#remove-a-pool).

## Change the account

When the password of the vCenter user changes, or the vCenter should use another user:

1. Open **Sources → Virtualization** and expand the vCenter.
2. Select **Change account**, enter the **User** and its **Password**, and select **Sign in and save**.

The server signs in with the new account first and keeps it only when it reaches the same vCenter. Jobs, restore
points and the trusted certificates stay.

## Set up a backup proxy

A job reads the disks of a VM's snapshot through a backup proxy: backdafuckup attaches each disk to the proxy VM, which
serves it to the server through its own connection. Nothing of the disk is copied onto the proxy.

Prepare the proxy VM:
- Linux x64 with systemd, any distribution. 2 vCPUs and 2 to 4 GB RAM are enough.
- The advanced setting `disk.EnableUUID = TRUE`, so that the guest sees the disks' serial numbers.
- A paravirtual SCSI controller with free places for the attached disks, ideally a second one (bus 1) beside the
  controller of the system disk.
- It sees the datastores of the VMs it serves: one proxy on each host with local datastores, one per cluster for shared
  datastores.
- It reaches the backup server on TCP 9555. The proxy opens the connection; the server needs no way into the proxy.

Then install it:

1. Open **Backup Infrastructure → Backup Proxies** and select **Add proxy**.
2. Enter a **Name**, for example the proxy VM's name. It shows in the job logs.
3. Select **Create install token**.
4. Keep **Linux** selected and copy the command.
5. Run the command as `root` on the proxy VM.
6. Wait until the proxy shows as online, then select **Done**.

The command holds a one-time install token and is shown only once. Updates, Windows proxies and repositories on proxies
are described in [Backup proxies](proxies.md).

## How a job chooses its proxy

By default a job chooses automatically. It uses a connected proxy whose VM is powered on, has a free SCSI place and sees
all datastores of the VM, in this order:
1. the proxy that holds the job's repository: it then writes the backup itself, and the data does not pass the backup
   server;
2. a proxy on the VM's host;
3. a proxy in the VM's cluster;
4. the proxy with the fewest disks attached.

The session log names the proxy and why others were not used.

To pin a job to certain proxies, choose them in **Backup proxies** in the job's section **Transport and performance**.
Only those proxies then read its disks, in the same order of preference. If none of them can, the VM fails with the
reason. A proxy marked **only when named** under **Backup Infrastructure → Backup Proxies** serves only the jobs that list
it.

## What a vSphere backup does

- The job takes a VM snapshot without memory, named `backdafuckup temporary snapshot`, and deletes it after the disks are
  read. Snapshots you made yourself are never touched. Snapshots with memory are not offered for vSphere VMs.
- The first backup of a VM turns on changed block tracking ([CBT](glossary.md#cbt)), also while the VM runs. The first
  backup reads only the allocated areas of each disk, later ones only the blocks changed since the previous backup. When
  the tracking is reset (for example by a Storage vMotion on some vSphere versions), the next backup reads the allocated
  areas again, with a warning that names the reason.
- Independent disks, raw device mappings and multi-writer disks are left out, with a warning: vSphere does not snapshot
  them.
- Disks a job leaves out of a VM (see [Settings per VM](backup-jobs.md#settings-per-vm)) stay in the VM's snapshot, because
  vSphere snapshots all disks of a VM, but they are neither attached to the proxy nor read.
- With the backdafuckup agent in a Windows VM, guest processing works as for XCP-ng: VSS, SQL Server and Active Directory
  (see [Guest agents](guest-agents.md)). Without the agent, VMware Tools quiesce the snapshot: VSS in Windows
  (application-consistent), frozen file systems in Linux (only file-system-consistent, with a warning). If the Tools
  cannot quiesce, the snapshot is taken again without quiescing, with a warning.
- A job installs a missing agent with its Windows credentials over SMB. When the VM has no address the server reaches on
  port 445, the job installs the agent through VMware Tools: the files go through the VM's ESXi host. With User Account
  Control on, use the built-in Administrator account or a domain account in the local Administrators group.
- After a crash of the backup server, the cleanup removes leftover backup snapshots and disks still attached to a proxy.

The settings of a job are described in [Backup jobs](backup-jobs.md).

VMs on VMFS6 datastores of an HPE Alletra MP can also be read from array snapshots: see
[Backup from storage snapshots](storage-snapshots.md).

## Restores into the vCenter

Restores write the disks through a backup proxy too. How to restore: [Restore an entire VM](restore-vm.md),
[Instant recovery](instant-recovery.md) and [Files and folders](file-restore.md).
