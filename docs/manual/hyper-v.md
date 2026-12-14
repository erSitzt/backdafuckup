---
audience: [administrator]
group: back-up
order: 13
---
# Microsoft Hyper-V

backdafuckup backs up the VMs of standalone Hyper-V hosts and of failover clusters, and restores VMs into them. On each
host a [host agent](glossary.md#host-agent) takes the checkpoints and reads and writes the virtual disks there. The
backup server needs no Microsoft software.

You need the Administrator role, and:
- Hyper-V hosts with Windows Server 2016 or later. A failover cluster counts as one connection; its VMs are backed up on
  the node that owns them.
- A Windows account that is an administrator on every host, local or in the domain, saved under
  **Administration → Credentials** (see [Accounts and permissions](permissions.md#hyper-v-hosts)). The server installs
  the host agents with it over SMB: port 445 and the share C$ of each host must be open to the backup server. Without
  it, install the host agents yourself, see [Host agents](#host-agents).
- The server address for agents, set under **Backup Infrastructure → Guest Agents** (see
  [Set the server address](guest-agents.md#set-the-server-address)). The host agents connect to it.
- A network path from each host to the backup server. The ports are listed in
  [Requirements and network ports](requirements.md).
- For application-consistent backups without the backdafuckup agent: the Hyper-V integration service **Backup (volume
  shadow copy)** in the guests.

## Add a Hyper-V host or cluster

1. Open **Sources → Virtualization** and select **Add pool, vCenter or Hyper-V**.
2. Select **Microsoft Hyper-V**.
3. Enter the DNS name of the host, or of the failover cluster, for example `hv-cluster01.example.com`.
4. Select **Next**.
5. Check the **Display name**; the name is suggested.
6. Select the **Windows administrator of the hosts**.
7. Select **Connect and add**.

The server installs the host agent on the host, or on the node that answers for the cluster name and then on every
other node, and waits until each agent is connected. Then it adds the connection. Hosts whose agent is connected are
left alone. While it installs, the dialog shows the host it works on and links to the session with the details.

Without an account, the dialog adds the host or cluster only when its host agents are already connected. A cluster is
added only when every node has one; the message names the nodes without.

The VMs of the host or cluster are then listed under **Sources → Inventory**, with their node and whether their disks
have [RCT](glossary.md#rct). VMs with a configuration version below 6.2 (made on Windows Server 2012 R2 and not
upgraded) have none: each backup reads their disks in full. **Upgrade Configuration Version** in Hyper-V Manager, with
the VM off, gives them RCT.

![The Inventory with a Hyper-V failover cluster: its VMs with power state, node, size, RCT and their newest backup](images/hyperv-inventory.png)

**Rescan** and **Remove** work as for a pool: see [Rescan a pool](xcp-ng-pools.md#rescan-a-pool) and
[Remove a pool](xcp-ng-pools.md#remove-a-pool).

## Host agents

The host agent is the backdafuckup proxy agent for Windows, running on the host as the service `backdafuckup-proxy`.
It connects to the backup server itself and is listed under **Backup Infrastructure → Backup Proxies**, named after the
host. It takes and removes the checkpoints, reads the disks for backups and writes them for restores. It updates itself
from the server and changes no setting of the host. Only when the Hyper-V or failover cluster module for Windows
PowerShell is missing does it add that Windows feature, without a restart, and say so in its log. More in
[Host agents on Hyper-V hosts](proxies.md#host-agents-on-hyper-v-hosts). The tab **Hosts** of the connection under
**Sources → Inventory** shows the host agent of each node:

![The nodes of a Hyper-V failover cluster in the Inventory: address, cluster, Windows version, host agent and the number of VMs](images/hyperv-nodes.png)

When a node joins the cluster, install the agent there:

1. Open **Sources → Virtualization** and expand the Hyper-V connection.
2. Select **Install host agents**, select the **Windows administrator of the hosts**, and select **Install**.

![A Hyper-V cluster expanded under Virtualization: Install host agents is open with the Windows administrator of the hosts chosen](images/hyperv-cluster.png)

The session shows each host it installs on. To install the agent by hand instead, add a Windows proxy on the host as
described in [Add a Windows proxy](proxies.md#add-a-windows-proxy). That install script needs `curl.exe`, which
Windows Server 2016 does not have: let the server install the agent on such hosts.

## What a Hyper-V backup does

- The job takes a [recovery checkpoint](glossary.md#recovery-checkpoint) of the VM, named `backdafuckup` and the restore
  point's id. Checkpoints you made yourself are never touched. The VM's memory is not saved.
- With guest processing on, the checkpoint is application-consistent: the backdafuckup agent in the VM runs VSS, with
  SQL Server and Active Directory as for the other platforms (see [Guest agents](guest-agents.md)), or without the agent
  the Hyper-V backup integration service runs VSS in the guest. If Hyper-V cannot quiesce the guest, the checkpoint is
  taken crash-consistent, with a warning. With guest processing off, it is crash-consistent.
- A VM that is off gets a checkpoint as well, without a guest to ask: its disks are at rest.
- After the disks are read, the checkpoint becomes a [reference point](glossary.md#reference-point): Hyper-V merges its
  files back, and the next backup asks resilient change tracking ([RCT](glossary.md#rct)) which blocks changed since
  then. The first backup reads only the allocated areas of each disk, later ones only the changed blocks. A VM keeps
  only the reference point of its newest backup.
- When a disk grew or its reference point is gone, the next backup reads the allocated areas again, with a warning that
  names the reason.
- Pass-through disks are left out, with a warning: Hyper-V does not take them into a checkpoint.
- For a generation 2 VM, the job saves the checkpoint's [guest state file](glossary.md#guest-state-file) with the UEFI
  variables and the vTPM, and for a VM with a vTPM also the checkpoint's configuration. If they cannot be read, the run
  warns; the disks are backed up all the same.
- A clustered VM is backed up on the node that owns it at that moment. After a live migration, the backup continues with
  the changed blocks.
- After a crash or restart of the backup server, the cleanup removes a checkpoint an interrupted backup left behind
  as soon as the host agents are connected again. Backups in between continue incrementally.

In the session of a backup, the data path shows the host agent of each node that read disks:

![A Hyper-V backup session: the host agent on each node reads the VHDX files from the cluster shared volume and sends the data to the backup server, which writes it into the repository](images/hyperv-session.png)

The settings of a job are described in [Backup jobs](backup-jobs.md).

## Restores into Hyper-V

A whole VM is restored to its original location or as a new VM on a host of your choice, onto a cluster shared volume
or one of the host's own volumes; each network adapter is connected to a virtual switch you choose. The disks become
dynamic VHDX files in a folder named after the VM. A VM whose disks are all on cluster shared volumes becomes a highly
available role of the cluster.

![The restore wizard for a Hyper-V VM at the step Target: the cluster, the name of the new VM, the host, and per disk the cluster shared volume or a node's own volume](images/hyperv-restore.png)

At the original location, the existing VM is shut down and renamed with `(replaced` and the date, or deleted with its
files when you choose so. The restored VM keeps the original's BIOS GUID and MAC addresses. A failed restore removes
what it created and gives the original its name back.

Every restored VM, a new one too, keeps the device ids of its network adapters, so the guest keeps their settings, such
as a static IP address (see [What a Hyper-V restore leaves out](restore-vm.md#what-a-hyper-v-restore-leaves-out)).

A restore writes the backed-up guest state file into the new VM before its first start, so the UEFI variables come
back. A vTPM keeps its contents on hosts that hold the original's key protector guardian; elsewhere the VM gets a new,
empty vTPM, with a warning. On a host older than Windows Server 2025, a VM without UEFI variables of its own may get
Secure Boot off. See [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

What a Hyper-V restore leaves out, such as pass-through disks, is listed in
[Restore an entire VM](restore-vm.md#what-a-hyper-v-restore-leaves-out).

How to restore: [Restore an entire VM](restore-vm.md),
[Quick rollback on Hyper-V](restore-vm.md#quick-rollback-on-hyper-v) and [Files and folders](file-restore.md).

[Instant recovery](instant-recovery.md) runs a Hyper-V VM, or a computer, within minutes from pass-through disks that the
host agent presents from the backup server. Its writes go into overlays on a cluster shared volume or a volume of the
host. **Migrate** later copies the disks into VHDX files and restarts the VM from them once.
