---
audience: [administrator]
group: back-up
order: 25
---
# Backup from storage snapshots

For VMs on an HPE Alletra MP (B10000), a backup job can read the disks from a snapshot of the array
([array snapshot](glossary.md#array-snapshot)) instead of from the VM snapshot. The VM snapshot is still taken, with
guest processing as usual. Then the array takes a snapshot of the volume, and the VM snapshot is deleted *before* the
disks are read. The VM snapshot exists for seconds instead of the whole backup: less changed data piles up in it, and
deleting it is quick.

It works for:
- XCP-ng LVM storage over iSCSI or Fibre Channel (LVHD);
- vSphere VMFS6 datastores.

For both, backdafuckup reads the layout on the LUN itself: read-only, without activating or mounting anything. These
readers are experimental. They are used only when you turn them on for the storage system, and every run checks them.

You need the Administrator role.

## What you need

1. The array as a storage system. It needs an account with the role edit in a domain that holds the volumes, and the
   Virtual Copy license. Add it under **Storage Hardware → Storage Systems** (see [Storage systems](storage-systems.md)).
2. The volumes turned on. In the storage system's list of volumes, turn on **Use** for each volume that backups may
   take snapshots of. A volume can be used only when one datastore or storage repository lies on exactly that LUN.
3. The experimental readers on. In the storage system's **Options**, turn on **Experimental readers: XCP-ng LVM
   storage (LVHD) and vSphere VMFS6 datastores** and select **Save options**. While it is off, backups do not use the
   array, whatever volumes are turned on.
4. A backup proxy with SAN access: a Linux proxy with `open-iscsi` installed and a network path to the array's iSCSI
   addresses (TCP 3260), or a Windows server whose iSCSI sessions to the array are connected. The Linux agent makes its
   SAN settings itself; **Backup Infrastructure → Backup Proxies** lists anything still missing. See
   [Backup proxies](proxies.md).
5. A host object for the proxy. The array presents a snapshot only to a host object that lists the proxy's iSCSI
   initiator name, in the volumes' domain. **Proxy access (iSCSI)** on the storage system shows for each proxy whether
   one exists; **Create host object…** creates it after it has shown the change.

For volumes replicated synchronously to a second array (HPE Peer Persistence), add *both* arrays as storage systems and
turn the volume on on both; each lists it as **primary** or **secondary**. Snapshots are taken only on the array where
the volume is primary, and the proxy needs a host object on both arrays. If only the secondary side is known, the VM is
read from its VM snapshot as usual, and the log says why.

## Turn it on in a job

1. Open **Backup Jobs** and select **Edit** in the job's menu (**⋮**).
2. Go to the step **Storage and processing** and open the section **Transport and performance**.
3. Turn on **Backup from storage snapshots**.
4. To keep groups small, tick **Limit VMs per array snapshot to** and enter the number of VMs.
5. Decide on **Failover to standard backup** (on by default).
6. In the step **Summary**, select **Save job**.

VMs whose disks all lie on turned-on volumes are read from array snapshots. Every other VM is read as usual (over NBD on
XCP-ng, through HotAdd on vSphere); the session log says why.

**Limit VMs per array snapshot to:** by default, all VMs of the job on the same volume share one array snapshot. Their VM
snapshots are taken one after another, then the array snapshot, then all VM snapshots are deleted. The more VMs share
one, the longer the first VM snapshot waits for the last. With a limit, the VMs of a volume are split into groups of that
size, each with its own array snapshot.

**Failover to standard backup:** when reading a VM from the array snapshot fails (the array snapshot, the proxy's login,
the disks on the LUN, the verify mode, deleting the VM snapshot early), the VM is read from its VM snapshot as usual.
Turned off, such a VM fails instead and the job's retries try again; a VM snapshot then never stays for a whole backup.
VMs that do not lie on a turned-on volume are read as usual either way.

The job chooses the proxy with SAN access by itself, the one that holds its repository first.

## How a backup runs

Before its first VM snapshot, the job finds out where each VM's disks lie. VMs whose disks lie on the same turned-on
volumes of one storage system form a group. The session log lists the groups, and each other VM with the reason it is
read from its VM snapshot. For each group:

1. The job takes the VM snapshots, with guest processing, and notes the changed blocks since the previous backup.
2. The array takes one read-only snapshot per volume, named `bdfu-…`, with an expiry.
3. The array presents the snapshot to the proxy's host object; the proxy logs in and opens the LUN read-only.
4. backdafuckup finds each disk on the LUN and compares it with what XCP-ng or vCenter reports. Any difference keeps the
   VM on the normal path.
5. In verify mode, a sample of each disk is also compared with the VM snapshot.
6. The VM snapshots are deleted; their change tracking stays for the next incremental backup. The disks are read from
   the array snapshot.
7. When the last VM of the group is done, the proxy closes the LUN, the presentation is removed and the array snapshot
   deleted.

While one group is read, the job takes the next group's VM snapshots. The storage system's **Batch window (s)** is how
long a group waits for the snapshot of its next VM. **Snapshot expiry (hours)** is when the array deletes a forgotten
snapshot by itself; while a snapshot is read, its expiry is moved forward.

## Checks and the verify mode

The first backups per reader and storage system run in verify mode (**Verify runs**, 5 by default): regions of each disk
are read from the array snapshot and from the VM snapshot and compared. Verify mode starts again when a server update
brings a new version of a reader. On vSphere it is also kept per ESXi version: a datastore written by an ESXi version
the reader has not verified yet (after an ESXi update, or a second cluster on the same array) is verified on its own,
and the log says so.

Every incremental backup also compares regions that change tracking reports as unchanged with the previous restore
point.

> [!WARNING]
> Any difference switches the reader off for that storage system. A difference in verify mode sends the VM to its VM
> snapshot, which still exists. A difference in the unchanged regions fails the backup of that VM, since its VM snapshot
> is gone, and no restore point is kept. Report such a case with the session log.

**Storage Hardware → Storage Systems** then shows the reader as switched off, with the reason, and an alert fires (see
[Monitoring with Prometheus](monitoring.md)). VMs on that storage are read from their VM snapshots until you select
**Turn back on**. Verify mode then starts again.

## vSphere datastores

- The disk read is the one under the VM snapshot, which the host closed for writing when it took the snapshot. The array
  snapshot waits at least the storage system's **Gap after VM snapshot (s)** after the last VM snapshot, so that the
  host has written the disk's block map.
- The reader is used only from a disk's second backup on, so that every run is checked against the previous restore
  point.
- A disk's first backup, the comparison in verify mode and the disks below are read through HotAdd. If the job has only
  a SAN proxy on a physical server, turn on [managed proxy VMs](vsphere.md#managed-proxy-vms) for the vCenter connection: the server then deploys a
  proxy VM in the vCenter that reads these disks, and the SAN proxy reads all others. Or give the job a proxy that is a
  VM of the vCenter as well.
- These disks are refused and read through HotAdd, and the log names the reason: a disk a host still had open for writing
  (an independent disk, for example), a raw device mapping, an encrypted disk or one with another I/O filter, a datastore
  that is not VMFS6 or lies on several LUNs, a snapshot chain that leaves the datastore, or a layout the reader has not
  verified.

## Leftovers

backdafuckup records every object it creates on the array before it creates it. After a crash, the cleanup removes the
presentations, then the snapshots, then the VM snapshots. Every ten minutes the server also looks for objects of its own
on the array that no record names, and removes those older than two hours. It removes an object only when the array
confirms it is backdafuckup's: the `bdfu-` name, the server's id in the comment, a snapshot of a recorded volume, not
presented elsewhere. Nothing else on the array is ever changed, and the array's own expiry removes a forgotten snapshot
in any case.

**Objects of this server on the array**, on the storage system, lists what is there now and how it will be removed.
