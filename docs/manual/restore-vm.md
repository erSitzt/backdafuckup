---
audience: [restore-operator]
group: restore
order: 20
---
# Restore an entire VM

This chapter is for restore operators who bring back a whole VM: over the original, or as a new VM next to it. It also
covers physical computers restored as VMs and VMs restored straight from tape.

You need:
- the Restore operator role, or Restore operator on an object group that holds the VM;
- the XCP-ng pool, vCenter or Hyper-V host or cluster the VM was backed up from, connected under **Sources →
  Virtualization**. If it is no longer connected, the VM can only be restored as a new VM into another one of the same
  kind.

A VM goes back to the kind of platform it was backed up from: an XCP-ng VM into an XCP-ng pool, a vSphere VM into a
vCenter, a Hyper-V VM into a Hyper-V host or cluster. With a role on an object group, it goes only into the pool,
vCenter or Hyper-V connection it was backed up from.

> [!TIP]
> Need the VM running within minutes? [Instant recovery](instant-recovery.md) runs it straight from the backup and moves
> it to production storage later, while it runs.

## Restore to a new location

A new VM is created next to the original; the original is not touched. Use it to get a copy, to restore into another
pool or vCenter, or to change the storage and networks.

![The restore wizard at the step Target: pool, name of the new VM, host and storage per disk](images/restore-wizard.png)

1. [Find the restore point](restore.md#find-a-restore-point) and select **Restore**.
2. Select **Entire VM**. The wizard **Restore Entire VM** opens.
3. In the step **Mode**, select **Restore to a new location or with different settings**.
4. Select **Next**.
5. Choose the **Target pool** (for a vSphere VM, the **Target vCenter**; for a Hyper-V VM, the **Target Hyper-V host or
   cluster**).
6. Check the **VM name**. It is the original name with `_restored` added.
7. Optionally choose a **Host** to run the VM on. On Hyper-V, empty means the host the VM ran on, or the host of the
   volume chosen below.
8. For a vSphere VM, choose the **VM folder** and the **Resource pool**. They are those of the original VM if it is in
   this vCenter.
9. Under **Storage per disk** (vSphere: **Datastore per disk (new disks are thin)**; Hyper-V: **Volume per disk (new
   disks are dynamic VHDX files)**), choose where each disk goes. On Hyper-V that is a cluster shared volume or a volume
   of the host.
10. Select **Next**.
11. In the step **Network**, choose a network for each NIC (on Hyper-V, a virtual switch). A NIC keeps its network if
    the target has one of the same name.
12. Leave **Generate new MAC addresses** on while the original exists.
13. For a vSphere or Hyper-V VM, choose the **Network connection at the first start**: **Automatic** keeps the NICs
    disconnected while the original VM exists (on Hyper-V they are then not connected to a switch).
14. Optionally tick **Power on the VM after the restore**.
15. Select **Next** and check the **Summary**.
16. Select **Restore**.

The session page opens and shows the progress. If a step is missing something, a warning under it says what, and
**Next** stays unavailable until you fix it.

> [!WARNING]
> A copy comes up with the original's settings inside the guest: its host name and IP addresses. Keep it off the
> network, or on an isolated one, while the original runs.

On vSphere the new VM gets a new BIOS UUID. Its disks are created as new thin disks in a folder named after the VM.

On Hyper-V the new VM gets a new BIOS GUID. Its disks become dynamic VHDX files in a folder named after the VM, holding
only the data. A VM whose disks are all on cluster shared volumes becomes a highly available role of the cluster; the
session log shows what the cluster reports about the new role.

## Restore to the original location

The VM comes back where it was backed up, with its name, its storage, its networks and its MAC addresses, so the guest
keeps its network settings (static addresses, DHCP reservations).

1. [Find the restore point](restore.md#find-a-restore-point) and select **Restore**.
2. Select **Entire VM**.
3. In the step **Mode**, select **Restore to the original location**. The text below says whether the VM still exists
   there.
4. If it still exists, tick **Replace the existing VM if it still exists**. The old VM is shut down and renamed, and its
   jobs then back up the restored VM.
5. Only if you do not want to keep the old VM, tick **Delete the replaced VM and its disks after a successful restore**.
6. Select **Next**. The step **Target** shows the original storage; you cannot change it here.
7. Select **Next**. The VM keeps its networks and MAC addresses.
8. Optionally tick **Power on the VM after the restore**.
9. Select **Next** and check the **Summary**.
10. Select **Restore**.

What happens to the existing VM:
- It is shut down and renamed `<name> (replaced <time>)`. It is kept unless you chose to delete it.
- It has the same MAC addresses as the restored VM. Do not start both at the same time.
- The restored VM gets a new VM id. Its backup jobs then back up the restored VM, starting with a full backup; the
  session log names each job.

If the VM no longer exists there, it is created again with its name, BIOS UUID and MAC addresses.

On Hyper-V the restored VM's disks go into a new folder next to the original's, and a clustered VM becomes a role of the
cluster again. The replaced VM stays a role as well, offline, under its new name.

A later restore from an older restore point treats the VM in use now as the original, not the renamed one.

> [!IMPORTANT]
> A running VM with the same name that is not the original (for example one you created by hand to replace it) stops the
> restore before anything is written. Restore to a new location, or shut that VM down or rename it first. A halted one
> only gives a warning.

## Quick rollback on vSphere

For a vSphere VM that still exists, quick rollback writes back only the blocks that changed since the restore point. It
takes minutes instead of hours for large disks. Use it for changes inside the guest, such as a failed update or
ransomware, not for damaged storage.

1. In the step **Mode**, select **Restore to the original location**.
2. Tick **Quick rollback: write back into the existing VM only what changed since the restore point**.
3. Optionally tick **Keep the safety snapshot instead of removing it**.
4. Select **Next** until you reach the **Summary**.
5. Select **Restore**.

The VM is shut down and a safety snapshot is taken. [Changed block tracking](glossary.md#cbt) tells which blocks
changed, and only these are written from the restore point. If anything fails, the VM goes back to the safety snapshot.
The VM is started again afterwards if it was running.

Quick rollback needs the VM with the same disks of the same size, and change tracking on since the restore point.
Afterwards change tracking is reset, so the next backup reads the disks completely.

> [!WARNING]
> Quick rollback is not offered for domain controllers: Active Directory would not notice that the domain controller
> went back in time. Restore it fully instead.

## Quick rollback on Hyper-V

For a Hyper-V VM that still exists, quick rollback works as on vSphere: only what changed since the restore point is
written back, into the same VM.

1. In the step **Mode**, select **Restore to the original location**.
2. Tick **Quick rollback: write back into the existing VM only what changed since the restore point**.
3. Optionally tick **Keep the safety checkpoint instead of removing it**.
4. Select **Next** until you reach the **Summary**.
5. Select **Restore**.

The VM is shut down (turned off if it does not shut down) and a standard checkpoint named
`backdafuckup rollback safety checkpoint` is taken. [RCT](glossary.md#rct) tells which areas changed since the restore
point, and only these are written from the restore point into the files the VM uses after the checkpoint.

Without change data since the restore point, the disks are compared with it instead, and only what differs is written.
That is the case after an earlier quick rollback, or when the VM's change tracking was reset. The disks are then read
once on the host, so it takes longer.

Afterwards change tracking is reset, so the next backup reads the disks completely. Then the safety checkpoint is
removed: Hyper-V merges the rollback into the disks. The VM is started again if it was running.

If anything fails before, the safety checkpoint is applied: the VM is as it was before the rollback, and it stays off.

Quick rollback needs the VM with the same VHDX disks of the same size. Checkpoints the VM already had stay; a saved state
is discarded. If you keep the safety checkpoint, delete it in Hyper-V Manager once you no longer need it: until then the
VM runs on it. As on vSphere, quick rollback is not offered for domain controllers.

## Resume a VM with its memory

XCP-ng restore points with the chip **RAM** hold the VM's memory as well. The VM can then continue where it was at the
backup, with its programs, sessions and caches, instead of booting.

1. In the step **Mode**, under **Memory**, select **Resume with memory: the VM continues where it was at the backup**.
2. Go on as for the original or a new location.
3. In the step **Network**, tick **Resume the VM after the restore**. Without it, the VM
   stays suspended and you can resume it later in Xen Orchestra.

Keep in mind:
- The VM resumes only in the pool it was backed up in, since its memory needs the same kind of CPUs.
- A copy at a new location resumes without network connections: its NICs are removed, because its memory holds the
  original's addresses and open connections. Add a NIC, for example on an isolated network, once it may be connected.
- At the original location the VM keeps its networks and MAC addresses.
- If the VM cannot be created suspended, the restore fails and removes what it created. Restore with **Boot from the
  disks (cold start)** instead.

> [!WARNING]
> Never resume a domain controller: it would continue its directory from the backup without Windows noticing a restore.
> The wizard offers only a cold start for VMs it knows as domain controllers. It cannot tell for a VM that never had the
> agent and was never backed up with guest processing.

## Restore a computer as a VM

A physical Windows computer comes back as a new VM in an XCP-ng pool, a vCenter or on Hyper-V. The computer itself is
not touched. You need the global Restore operator role: the VM goes into a pool, vCenter or Hyper-V host of your choice.
With the role on an object group, restore the computer's files instead ([Files and folders](file-restore.md)).

1. [Find the restore point](restore.md#find-a-restore-point) of the computer and select **Restore**.
2. Select **As a VM (XCP-ng, vSphere or Hyper-V)**. The wizard **Restore Computer as VM** opens.
3. In the step **Hardware**, check **CPUs** and **Memory (GiB)**. They are the computer's.
4. For a vCenter as the target, choose the **Disk controller** and the **Network adapter**. The
   automatic choices are drivers Windows already has.
5. Leave **Adapt Windows to boot on the VM's disk controller** on.
6. Select **Next**.
7. Choose the **Target pool, vCenter or Hyper-V**.
8. Check the **VM name**. It is the computer's name with `-vm` added.
9. Optionally choose a **Host**.
10. For a vCenter, choose the **VM folder** and the **Resource pool**.
11. Choose the storage for each disk.
12. Select **Next**.
13. Choose a network for each of the computer's network adapters.
14. Leave **Connect the network at the first start** off while the computer runs.
15. Select **Next** and check the **Summary**.
16. Select **Restore**.

What the VM gets:
- The computer's firmware (UEFI or BIOS) and Secure Boot if it had it.
- New MAC addresses. Its network adapters start without traffic unless you connected them: on vSphere they are
  disconnected (connect them in vCenter); on XCP-ng they pass no traffic until you set their locking mode to network
  default in Xen Orchestra; on Hyper-V they start without a switch (connect them in Hyper-V Manager).
- With the boot adaptation on, Windows starts the drivers of virtual disk controllers. Without it, a Windows that only
  knew its own controller (NVMe, RAID) stops with INACCESSIBLE_BOOT_DEVICE. The backup itself is not changed.
- A domain controller is marked to restore Active Directory non-authoritatively at its first start.

On XCP-ng:
- The VM is made from the pool's template for its Windows version. Windows sees its disks as emulated IDE disks until
  the XCP-ng guest tools are installed.
- Secure Boot needs the pool's UEFI certificates. An administrator installs them on the pool with
  `secureboot-certs install`; without them the VM starts without Secure Boot, with a warning.
- Disks over 2040 GiB do not fit VHD storage.

On vSphere, the disk controller VMware Paravirtual and the network adapter VMXNET3 need VMware Tools on the computer
before the backup.

On Hyper-V:
- A UEFI computer becomes a generation 2 VM with its disks on the synthetic SCSI controller, the boot disk first. A BIOS
  computer becomes a generation 1 VM that boots from IDE; its other disks are on SCSI.
- Secure Boot uses the template for Windows. The VM gets the synthetic network adapter. Windows has the drivers for
  both, and the boot adaptation starts the SCSI driver at boot.
- The **Disk controller** and **Network adapter** choices do not apply.

## Restore a VM from tape

A restore point whose copy is on tape can be restored directly from there, even when the disk copy is gone. You need the
global Restore operator role.

1. Open **Storage Hardware → Tape** and the tab **On tape**.
2. Select **Restore VM…** in the row of the restore point. The wizard **Restore Entire VM from Tape** opens.
3. Go through the steps as for a [new location](#restore-to-a-new-location) or the
   [original location](#restore-to-the-original-location).

The server first reads the restore point from tape into a cache on its own disk, frees the drive, and then restores the
VM from there. The cache needs the size of the copy plus 5 % of free space; with less, the session fails at once and
says so. A tape that is not in the library is asked for.

Nothing is added to a repository. To keep the restore point, or to restore files, databases or Kubernetes namespaces
from it, bring the copy back into a repository with **Bring back…** instead (see [Tape](tape.md)).

## Domain controllers

A restored domain controller gets a new VM generation id. At its first start Windows restores Active Directory
non-authoritatively and takes the newer changes from the other domain controllers. A copy next to the original has the
same name, addresses and computer account: connect it only to an isolated network. The wizard warns about both. Read
[Restore a whole domain controller](active-directory.md#restore-a-whole-domain-controller) before you restore one.

Single users, groups or group policies come back without restoring the VM: see [Active Directory](active-directory.md).

## Disks not in the restore point

A restore point may lack some of the VM's disks: disks the job leaves out (see
[Settings per VM](backup-jobs.md#settings-per-vm)), disks marked `[NOBAK]`, and vSphere disks that cannot be
snapshotted. The step **Target** names them under **Disks not in the restore point**.
- By default the restore creates them empty, of their original size: on their original storage, otherwise next to the
  restored disks.
- **Leave out disks that are not in the backup** restores the VM without them. A Linux VM that mounts them at boot needs
  `nofail` for them in `/etc/fstab`, otherwise it stops at boot.
- A VM that resumes with its memory gets every disk it had, so the switch is off then.

The wizard warns when the restore point lacks the disk the VM boots from: the restored VM does not start. It also warns
when a restore to the original location replaces the VM: the data of the disks not in the restore point is then only on
the replaced VM, until you delete it.

## What a Hyper-V restore leaves out

These are not restored on Hyper-V:
- pass-through disks (they are not in the backup; the log names them);
- the contents of a virtual TPM: a guest whose BitLocker keys are in the TPM asks for its recovery key;
- DVD drives, Fibre Channel adapters and devices assigned to the VM;
- the VM's own checkpoints, its automatic start and stop actions and its integration service settings.

The restored VM gets the backed-up generation, Secure Boot template, processor count, memory (with dynamic memory and its
bounds), disks on their controllers, network adapters with their VLAN and the boot order with the first disk first.

The network adapters keep the device ids the guest knows them by, so the guest keeps their settings, such as a static IP
address. Restore points from before this was backed up do not have them: the guest then finds new adapters and starts
with an automatic address; set the address again in the guest. A copy whose network you connect while the original runs
has the original's static IP address too.

## What a vSphere restore leaves out

These are not restored on vSphere:
- tags and custom attributes, and storage policies;
- the NVRAM with the UEFI boot entries (Windows and Linux boot through their fallback boot loader);
- the contents of a virtual TPM;
- CD-ROM, USB and serial devices.

The disks get new UUIDs. An `/etc/fstab` that names a disk by `/dev/disk/by-id/scsi-36000c29…` must be adjusted; one
that names file systems by their UUID works.

## After the restore

The session page shows the progress and the log; you find the session later under **History**, as a VM restore. A VM
restored to a new location is an ordinary VM: add it to a backup job if you keep it (see
[Create a backup job](backup-jobs.md#create-a-backup-job)).
