# Spike S1: which VM disk a guest volume is on

Date: 2026-12-02. Question: can the agent tell which of the VM's disks a volume of the guest lies on, so that databases
on excluded disks can take the path of databases on iSCSI disks (not in the restore point, no catalog entry, a
warning)? Checked read-only in two Windows test VMs, comparing `Get-Disk` / `Win32_DiskDrive` in the guest with the
disks the platform reports.

## vSphere (Windows Server 2022, LSI Logic SAS, `disk.EnableUUID = TRUE`)

| Guest (`Get-Disk`) | Value | vCenter |
|---|---|---|
| `SerialNumber` | `6000c29a…01234567` (32 hex digits, lower case) | `backing.uuid` of the `VirtualDisk`, `6000C29A-…-…01234567` without dashes |
| `UniqueId` | the same in upper case | |
| `Location` | `… Adapter 0 : Port 0 : Target 0 : LUN 0` | controller bus 0, unit number 0 |
| `BusType` | `SAS` (the guest's own iSCSI disks show `iSCSI`) | |

- With `disk.EnableUUID = TRUE` the serial number is the VMDK's UUID: an exact match.
- Without it Windows sees no serial number. Then only the SCSI address remains: port = the controller's bus number,
  target = the disk's unit number. That match is weaker (two controllers of different types can both be bus 0), so
  the agent reports it as "matched by position" and the server matches only when the controller type agrees.

## XCP-ng (Windows Server 2019, XenServer PV storage driver)

| Guest | Value | XAPI |
|---|---|---|
| `Get-Disk` `UniqueId` (SCSI page 0x83) | `XENSRC  1a2b3c4d-5e6f-4a7b-…` | the VDI's uuid (`SourceDiskId` of the restore point) |
| `Get-Disk` `SerialNumber` (page 0x80) | `1a2b3c4d-5e6f-4a` | the first 16 characters of the VDI's uuid only |
| `Win32_DiskDrive` `SCSITargetId` | `0` | the VBD's `userdevice` (`DiskKey` of the restore point) |
| `FriendlyName` | `XENSRC PVDISK` | |

- The device identification page carries the full VDI uuid after the vendor `XENSRC`: an exact match.
- The serial number the agent reads today (`IOCTL_STORAGE_QUERY_PROPERTY`, `StorageDeviceProperty`) is cut to 16
  characters, so the agent also has to read `StorageDeviceIdProperty` (page 0x83).
- The target id is the `userdevice` and serves as the fallback.

## Result

The mapping works on both platforms, so task 5 follows the plan's first branch:

- The agent reports, per volume, the disks it lies on: serial number, the page 0x83 identifier, bus type, and SCSI
  port, target and LUN.
- The server matches them to the VM's disks. Order: VDI uuid or VMDK uuid first; then the SCSI target with `userdevice`
  (XCP-ng) or with the controller and unit (vSphere).
- Databases and NTDS on a volume whose disks are all excluded get `NotInBackupReason` ("on a disk the job leaves out"),
  as the iSCSI disks do since dce2efa.
- A volume the server cannot match keeps today's behaviour, and the session warns that databases on excluded disks may
  be missing from the restore point.
