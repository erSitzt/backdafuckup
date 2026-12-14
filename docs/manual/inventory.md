---
audience: [everyone]
group: back-up
order: 70
---
# Inventory

**Sources → Inventory** shows the VMs, hosts, storage and networks of every XCP-ng pool, vCenter and Hyper-V host or
cluster as they report them,
and whether each VM has a backup. Use it to find VMs that no job backs up. Every user with a global role can open it,
from Read-only up; changing anything happens elsewhere.

The inventory lists VMs of pools, vCenters and Hyper-V connections only. Kubernetes namespaces are under **Sources →
Kubernetes Clusters** (see [Kubernetes clusters](kubernetes.md)), physical computers under **Sources → Computers**. If
none is added yet, add one under **Sources → Virtualization** first.

## The VM list

Each pool, vCenter or Hyper-V connection is a panel of its own. Its head shows how many VMs it has, how many run, how many have a backup, and
how many hosts. The tab **VMs** lists its VMs:

![The Inventory: the pool's VMs with power state, host, size, change tracking and their newest backup](images/inventory.png)

| Column | What it shows |
|---|---|
| **Name** | The VM's name, with its guest operating system (vSphere) or its description (XCP-ng) below it. |
| **Power** | Running, Off, Suspended or Paused. |
| **Host** | The host the VM runs on. Hover over it for the full name. |
| **vCPU**, **Memory**, **Disks** | The VM's size: virtual CPUs, memory, and the size and number of its disks. |
| **CBT** | A check mark when [changed block tracking](glossary.md#cbt) is on, so incremental backups read only what changed. A dash when it is off; a job turns it on with its first backup. On Hyper-V the column is **RCT**: a check mark when all disks are VHDX files with [resilient change tracking](glossary.md#rct), a dash when a VHD or pass-through disk has none. |
| **Newest backup** | How old the VM's newest restore point is, and the jobs that back it up. **no restore point** means a job holds the VM but has not backed it up yet. **none** means no job backs it up and there is no restore point. |

Select a column head to sort by it. Select the age under **Newest backup** to open the VM's restore points in
**Backups & Restore**.

On a narrow screen the less important columns are hidden.

## Find VMs without a backup

1. Open **Sources → Inventory**.
2. Select **Without backup**. Every panel now lists only the VMs that no job backs up and that have no restore point.
3. Add the VMs you want to protect to a backup job (see [Backup jobs](backup-jobs.md)).

**Running** lists only VMs that run, and **All VMs** lists every VM again. **Search by name, host or guest OS** narrows
the list further. The tab name says how many VMs it shows, for example "VMs (3 of 42)".

On **Home**, the card **Key figures** counts under **Protected VMs** how many VMs have no restore point yet; its **show**
link opens this page.

## Storage, networks and hosts

Each panel has three more tabs. The search narrows them by name.

- **Storage:** the storage repositories or datastores with their type, how full they are and their size; for Hyper-V
  the cluster shared volumes and each host's volumes. Shared storage is marked **shared**.
- **Networks:** the networks of the pool. For XCP-ng with their **Bridge**, **MTU** and whether [NBD](glossary.md#nbd)
  is enabled on them (**NBD**: `tls` or `insecure`); for vSphere with their **Type** (standard network, distributed port
  group, NSX network); for Hyper-V the virtual switches. How to enable NBD on a pool network is in
  [XCP-ng and XenServer pools](xcp-ng-pools.md).
- **Hosts:** each host with its **Address** and the number of its **VMs**; for vSphere also its **Cluster**, **Version**
  and **State** (for example maintenance); for Hyper-V its failover **Cluster**, its **Windows** version and its **Host
  agent**, the proxy named after the host under **Backup Infrastructure → Backup Proxies**.
