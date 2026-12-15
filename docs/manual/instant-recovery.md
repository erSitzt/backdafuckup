---
audience: [restore-operator]
group: restore
order: 30
---
# Instant recovery

[Instant recovery](glossary.md#instant-recovery) runs a vSphere, XCP-ng or Hyper-V VM, or a physical computer as a VM,
straight from its restore point within minutes, before anything is copied. While it runs, you move it to production storage
(**Migrate**), or you stop it when you no longer need it.

You need:
- the Restore operator role, or Restore operator on an object group that holds the VM. With the role on a group, the VM
  runs only in the pool or vCenter it was backed up from. A computer as a VM needs the global role.
- on vSphere and XCP-ng, the NFS server for instant recovery turned on by an administrator (see
  [Before the first instant recovery](#before-the-first-instant-recovery)). Hyper-V does not need it.

## How it works

- The backup server serves the restore point's disks over NFS 3: as a datastore on vSphere, as a storage repository (SR)
  on XCP-ng. Its name starts with `bdfu-ir-`. One host you choose mounts it.
- The VM is created around these disks, by default named `<name> (instant)`, next to the original, and powered on.
- The VM reads its disks from the repository. What it writes goes into an overlay on the backup server; the backup
  itself is never changed.
- The restore points it runs from are kept until the instant recovery ends.
- A VM runs on the platform it was backed up from. A computer runs on any of them.
- The VM starts with the [UEFI variables](glossary.md#uefi-variables) of its restore point, if it holds them, as after
  a restore. A vTPM does not keep its contents (see [Limits](#limits)). Without UEFI variables of its own, Secure Boot
  may go off (see [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)).

On Hyper-V there is no NFS. The [host agent](hyper-v.md#host-agents) of the host you choose reads the restore point's
disks from the backup server, over the connection it already has, and presents them to its own host as iSCSI disks on
127.0.0.1. The VM runs from these disks as pass-through disks. What it writes goes into overlays in a folder `bdfu-ir-…`
on a storage you choose: a cluster shared volume, or a volume of the host.

An instant recovery is meant to be short: migrate or stop it soon. After 24 hours (by default) the session log warns.

## Before the first instant recovery

An administrator prepares the backup server once:

1. Turn on the NFS server for instant recovery in the server's configuration and restart the service (see the
   [configuration reference](configuration.md)). Until then the **Instant Recovery** page says that instant recovery is
   off on this backup server.
2. Let the hosts reach the backup server on TCP/UDP 111 (portmapper), TCP 2049 (NFS) and TCP/UDP 20048 (MOUNT): from
   the VMkernel addresses of the ESXi hosts, and from the interface addresses of the XCP-ng hosts. See
   [Requirements and network ports](requirements.md).
3. For vSphere, give the vCenter account the privileges for instant recovery (see
   [Accounts and permissions](permissions.md)).
4. Plan room for the overlay on the backup server: what the VMs write until they are migrated or stopped, plus their
   swap files when the ESXi host has no swap datastore of its own.

On a Linux backup server the kernel's NFS server must not run, since it holds port 2049. On a Windows backup server the
Windows role Server for NFS must not be installed. The Windows installer script adds the firewall rules, limited to the
hosts' addresses:

```powershell
.\install-service.ps1 -InstantRecoveryFirewall -NfsClients 192.0.2.11,192.0.2.12
```

### Hyper-V hosts

Steps 1 to 4 are for vSphere and XCP-ng only. A Hyper-V host needs:
- its [host agent](hyper-v.md#host-agents), connected. It opens no new port: the disks come through its connection to the
  backup server.
- the Microsoft iSCSI Initiator Service not disabled. The agent starts it when it is stopped.
- the SAN policy that keeps new shared disks offline, as Windows Server has it by default (`Get-StorageSetting` shows
  `OfflineShared` or `OfflineAll`). With another policy the agent refuses, since Windows would bring the disks online
  on the host. The message names the command that sets the policy.
- room on the storage you choose for what the VMs write until they are migrated or stopped.

## Start an instant recovery

1. [Find the restore point](restore.md#find-a-restore-point) and select **Restore**.
2. Select **Entire VM** for a VM, or **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)** for a computer.
3. For a VM, select the link **Instant recovery** in the step **Mode** of the wizard (in the note "Needed right now?").
   The **Instant Recovery** page opens with a form to run the VM now.
4. Choose the **vCenter, XCP-ng pool or Hyper-V host**.
5. Choose the **ESXi host**, the **XCP-ng host** or the **Hyper-V host** that runs the VM.
6. On vSphere and XCP-ng, read the check below the host. It names the host's addresses, the ports the backup server's
   firewall must let in, and any problem with the host. A host that is disconnected, in maintenance mode or at its limit
   of NFS datastores cannot be used. On Hyper-V, choose the **Storage for what the VM writes** instead: a cluster shared
   volume, or a volume of the host. A cluster shared volume is preselected if there is one, else the host's volume with
   the most free space.
7. Check the **VM name**.
8. For vSphere, optionally choose a **VM folder** (empty: the datacenter's VM folder) and a **Resource pool** (empty:
   the host's cluster).
9. Choose a network for each NIC.
10. Leave **Connect the NICs at power-on** off while the original VM may still run with the same addresses.
11. If the restore point lacks disks of the VM (see [Disks not in the restore point](restore-vm.md#disks-not-in-the-restore-point)),
    they start empty. **Leave out disks that are not in the backup** runs the VM without them.
12. On vSphere and XCP-ng, optionally enter a **Limit for what the VM writes (GiB)**. Empty: the free space of the
    overlay volume. On Hyper-V the free space of the chosen storage is the limit.
13. Select **Start instant recovery**.

The session page opens. The VM is listed on **Restore → Instant Recovery** while it runs.

The VM gets new MAC addresses. Without **Connect the NICs at power-on**, its NICs start disconnected on vSphere (connect
them in vCenter later); on XCP-ng they pass no traffic until you switch them on in Xen Orchestra; on Hyper-V they start
without a virtual switch (connect them in Hyper-V Manager later).

> [!IMPORTANT]
> An ESXi host without a swap datastore of its own puts the VM's swap file, as big as its memory, into the instant
> recovery's datastore. The write limit must then be at least the VM's memory plus 1 GiB; the form tells you the
> minimum.

A computer runs as a VM built from its facts: its CPUs, memory and firmware. On vSphere it gets an LSI Logic SAS
controller and an E1000E network adapter; on XCP-ng it is made from the pool's template for its Windows; on Hyper-V it
gets the synthetic SCSI controller and network adapter. Windows is
adapted to boot there in the overlay; the backup is not changed.

## Watch a running instant recovery

**Restore → Instant Recovery** lists the running instant recoveries:
- **Runs on**: the pool or vCenter and the host.
- **Datastore**: the datastore or SR and its export on the backup server; on Hyper-V the instant recovery's folder on
  the host.
- **Age**: how long it has run.
- **Written**: what the VM has written into the overlay, and the limit with a bar (on Hyper-V there is no limit).
- **State** and the button **Session log**.

Ended ones are listed under **Finished**.

## Migrate to production storage

Migrating moves the VM's disks to production storage while the VM runs. Afterwards it is an ordinary VM.

1. Open **Restore → Instant Recovery**.
2. Select **Migrate** in the row of the instant recovery.
3. Choose the **Datastore** (vSphere), the **SR** (XCP-ng) or the **Storage** (Hyper-V: a cluster shared volume or a
   volume of the host the VM runs on).
4. For vSphere, optionally choose another **Host**.
5. For vSphere, choose **Thin disks** or **Thick disks (lazy zeroed)**.
6. Select **Migrate**.

The session log shows the progress. When the disks are moved, the datastore or SR of the instant recovery is removed
and the overlay is deleted. Add the VM to a backup job (see [Create a backup job](backup-jobs.md#create-a-backup-job)).

- On vSphere, Storage vMotion copies the disks and files.
- On XCP-ng the disks move one after the other. The SR must be attached to the host the VM runs on (a shared SR, or one
  of that host), and the VM must be running.
- On Hyper-V the host agent copies the disks into dynamic VHDX files in a folder named after the VM on the storage,
  while the VM runs. Then the VM is shut down cleanly through its integration services, gets the files in place of its
  pass-through disks, and starts again: it is down for about a minute. Its configuration moves into the same folder, out
  of the instant recovery's folder; if that fails, the log warns and names where it stayed. On a cluster shared volume
  the VM becomes a role of the cluster. A VM that is saved or paused, or that does not shut down cleanly, is not
  switched and keeps running as it was.
- A migration that fails leaves the VM running from the backup server and says why.

## Stop an instant recovery

> [!WARNING]
> Stopping removes the VM. What it wrote since it started is lost. Migrate it instead to keep it.

1. Open **Restore → Instant Recovery**.
2. Select **Stop** in the row of the instant recovery.
3. Type the VM's name to confirm.
4. Select **Stop**.

The VM is powered off and removed, and the datastore or SR is removed; the overlay is deleted. On Hyper-V the host
agent ends the iSCSI disks and deletes the overlays with the folder `bdfu-ir-…`. Nothing on other storage
is deleted: on vSphere the VM is only unregistered. A VM that has a disk on another datastore or SR (added by hand) is
not stopped; migrate it instead. Stopping the session under **History** is the same as **Stop**.

If you migrate or delete the VM by hand in vCenter, the instant recovery notices it within seconds and ends once no VM
is left on its datastore.

## While it runs

- The backup service restarts: the VM's disk access waits until the service is back, then goes on. Guests tolerate
  pauses up to their disk timeout. Update the backup server only after migrating.
- The host agent restarts (Hyper-V): it presents the disks again with what the VM wrote, and connects them to the
  backup server as soon as it is back. Meanwhile the VM's disk access waits, as for a restart of the backup service.
  The agent does not update itself while an instant recovery runs on its host.
- The write limit is reached (vSphere): ESXi pauses the VM with the question "There is no more space for virtual
  disk …". The VM cannot go on with this instant recovery. Stop it (what it wrote is lost) and start again with a higher
  limit, or none.
- It runs long: after 24 hours (by default) the session log warns, and the monitoring raises an alert (see
  [Monitoring with Prometheus](monitoring.md)).

## Limits

- vSphere: one host per instant recovery (**Migrate** can change the host). Encrypted disks are refused. A virtual TPM
  is not carried over: Windows on a volume that BitLocker protects with the TPM does not start without its recovery key.
  A full restore keeps the vTPM (see
  [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)). The VM home is not
  encrypted, so the saved UEFI variables of an encrypted VM home are not used: the VM starts with the ESXi defaults.
  Disks left out of the backup start empty; physical raw device mappings are not in backups.
- XCP-ng: one host per instant recovery; disks up to 2040 GiB. The contents of a vTPM are not in the backup.
- Hyper-V: one host per instant recovery. The VM runs from pass-through disks: it takes no checkpoints, so it is not
  backed up, and it cannot be moved to another node of the cluster, until it is migrated. Do not restart the host while
  an instant recovery runs on it: Windows can number the disks differently afterwards. A vTPM comes back new and
  empty: BitLocker with a TPM protector asks for its recovery key.
- How many instant recoveries run at the same time, and how many VMs one may have, is set in the
  [configuration reference](configuration.md).

## When the host cannot mount

The session fails and names the host, the backup server's address and export, and what the NFS server saw of each of the
host's addresses, for example: "192.0.2.21 has not reached this server on any of 111/tcp (portmapper), 20048/tcp
(MOUNT), 2049/tcp (NFS)". Everything the start created is removed again.

Check the firewall between the host and the backup server. If the host reaches the backup server through another of its
addresses, through NAT or by name, an administrator sets the address the host mounts from in the
[configuration reference](configuration.md).
