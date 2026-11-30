---
audience: [administrator]
group: administration
order: 30
---
# Storage systems

For [backups from storage snapshots](storage-snapshots.md), backdafuckup takes a snapshot of the storage array's volume
right after the VM snapshot, removes the VM snapshot within seconds, and reads the disks from the array snapshot through
a [backup proxy](glossary.md#backup-proxy). This chapter shows how to connect an array and prepare it. How jobs use it is
in [Backup from storage snapshots](storage-snapshots.md).

This chapter is for administrators. You need:
- the Administrator role (operators can test the connection and refresh the volume list);
- a storage array of a [supported type](#supported-types);
- a backup proxy with SAN access (see [SAN access for storage snapshots](proxies.md#san-access-for-storage-snapshots)).

## Supported types

Each storage system has a type. You choose it when you add the system, and the list shows it next to the name. The
type decides how the server talks to the array and which storage on it backups can read from array snapshots.

| Type | Management API | Account | Storage backups read from snapshots |
|---|---|---|---|
| HPE Alletra Storage MP B10000 | WSAPI, port 443 | **WSAPI user** with the role *edit* | XCP-ng LVM storage over iSCSI or Fibre Channel; vSphere VMFS 6 datastores |

More types are planned. The sections below describe the HPE Alletra MP.

## What the array needs

- An account for its WSAPI with the role *edit* in a domain that holds the volumes. No other rights are needed. The
  console warns when the account may read the array but not take, present or delete snapshots.
- A snapshot license (Virtual Copy, or a license that includes all features). The console shows a warning when the
  array lists none or it has expired.
- Supported storage: XCP-ng LVM storage over iSCSI or FC (LVHD), and vSphere VMFS6 datastores. Each storage
  repository or datastore must lie on exactly one volume of the array.
- A host object for each proxy that lists the proxy's iSCSI initiator name (see
  [Give the proxies access](#give-the-proxies-access)).

backdafuckup takes snapshots only of volumes you turn on, names everything it creates `bdfu-…` with its own id in the
comment, and never changes or deletes anything else on the array.

## Add a storage system

1. Open **Storage Hardware → Storage Systems** and select **Add storage system**.
2. Choose the **Type**. The line below it names the storage that backups can read from its snapshots.
3. Enter the array's management address in **Host name or IP address**, for example `192.0.2.20`. **Port** is the
   type's port (443).
4. Select **Next**. The console shows the array's certificate.
5. Compare the certificate's SHA-256 with the one your browser shows for the array's management interface. Then select
   **Trust certificate**.
6. **Name:** a name for the array in the console.
7. The account of the array and its **Password**. The field is named after the type's account, for example
   **WSAPI user**.
8. Select **Connect and add**.

The console signs in, reads the array's volumes and finds the datastores and storage repositories on them by their WWN.
It shows how many volumes with a datastore or storage repository it found.

## Turn on volumes

Backups take snapshots only of volumes that are turned on.

1. In the array's **Volumes** list, turn on **Use** for a volume. Only volumes with a datastore or storage repository
   can be turned on.
2. Read the message and select **Turn on**.

Then open **Options** and turn on **Experimental readers**, and select **Save options**. Without it, backups do not use
the array at all, whatever volumes are turned on.

The line under the array's name says whether backups use it now, and if not, why: the readers are off, no volume is
turned on, or the account may not take snapshots.

**Refresh mapping** reads the volumes and their datastores again, for example after you created a datastore. It needs
the Operator role.

## Give the proxies access

The array presents each snapshot only to a host object, never to a host set. Each proxy that reads snapshots needs a
[host object](glossary.md#host-object) on the array that:
- lists the proxy's iSCSI initiator name (it shows under the proxy's row on **Backup Proxies**);
- has the persona Generic-ALUA, which HPE names for Linux hosts;
- is in the domain of the volumes, or in a domain set that holds it.

**Proxy access (iSCSI)** shows, for each proxy, its initiator name, the host object that lists it (with persona and
domain), and whether the proxy reaches the array's iSCSI addresses on TCP port 3260. A proxy that reaches none of them
needs a network interface in the array's iSCSI network, or a route to it.

### Create a host object

Create the host object on the array yourself, or let the console create it:

1. In **Proxy access (iSCSI)**, select **Create host object…** in the proxy's row.
2. The dialog reads the array first: that no host object lists the initiator yet, that the name is free, and the domain
   of the turned-on volumes.
3. Check **Host object name** (up to 31 letters, digits, `.`, `-` or `_`) and **Domain**. If you change them, select
   **Show the changes for this name and domain**.
4. Read what would be changed: the call to the array's REST API, and the same change as a line for the array's CLI.
5. Select **Create on the array**.

Nothing changes on the array before step 5. Creating needs an account with the role *edit*; with an account that may only
read the array, run the CLI line as an array administrator instead. backdafuckup never changes or removes host objects. To remove one
later, once no backup uses it, run the line the dialog shows under "To remove it later".

## Replicated volumes

A volume replicated synchronously to a second array (HPE Peer Persistence) has the same WWN on both arrays, and the hosts
see it through both.

1. Add both arrays as storage systems.
2. Turn the volume on in both arrays. Each array lists it as *primary* or *secondary*.
3. Give each proxy a host object on both arrays.

Snapshots are taken only on the array that holds the volume's primary side. After a switchover, the side is checked
again before every snapshot; **Refresh mapping** updates what the console shows. If only the secondary array is known,
the VM is read from its VM snapshot as usual, and the session log says why.

## Options

Open **Options** in the array's panel, change the values and select **Save options**.

| Option | What it does | Default |
|---|---|---|
| **Snapshot expiry (hours)** | The array removes a forgotten snapshot by itself after this time. | 6 |
| **Batch window (s)** | How long a group of VMs waits for the snapshot of its next VM, so that one array snapshot serves them all. 0: each VM gets its own array snapshot. | 60 |
| **Verify runs** | The first backups per reader also compare a sample of each disk with the VM snapshot. | 5 |
| **Gap after VM snapshot (s)** | The array snapshot waits this long after the last VM snapshot, so that the hosts have finished writing (vSphere). | 2 |
| **Experimental readers: XCP-ng LVM storage (LVHD) and vSphere VMFS6 datastores** | Lets backups read the disks from array snapshots. Off: backups do not use this array. | off |

The readers are experimental because backdafuckup reads the layout on the LUN itself, read-only. Every disk is checked
against what XCP-ng or vCenter reports before the VM snapshot is removed. Every incremental backup compares regions that
change tracking reports as unchanged with the previous restore point. Below the options, each reader shows its state:
in verify mode with the number of backups compared, or verified.

## When a reader is switched off

Any difference found by these checks switches the reader off for the array. The array's panel then shows why, with
**Turn back on**, and the alert *BackdafuckupArrayReaderSwitchedOff* fires (see [Monitoring with Prometheus](monitoring.md)).
While it is off, VMs on the array's volumes are read from their VM snapshots as usual; no data is at risk.

Report such a case with the session log. **Turn back on** switches the reader on again once the cause is known; the next
backups run in verify mode again.

## Objects of this server on the array

**Objects of this server on the array** lists the snapshots and presentations backdafuckup has on the array now. While
backups run, the snapshots and presentations of the running backups are listed there.

Each object is recorded before it is created. After a crash, the cleanup removes what was recorded. Objects of this
server that no record names are removed after two hours. The snapshot expiry removes a forgotten snapshot in any case.

## Change or remove a storage system

- **Test** signs in to the array and reads its state again. It needs the Operator role.
- **Edit** (pencil) changes the name, the account or the address. An empty password keeps the stored one. Saving signs in
  with the new settings first and changes nothing if that fails. A new address needs its certificate confirmed and must
  lead to the same array (its serial number is compared); another array is a storage system of its own. Turned-on
  volumes and options stay.
- **Remove** (bin) makes the server forget the array and its volumes. It is refused while snapshots or presentations of
  this server are still on the array. Nothing on the array is changed.
