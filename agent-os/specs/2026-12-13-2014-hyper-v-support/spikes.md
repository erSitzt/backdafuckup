# Spike results (Task 2)

Lab: two nested Hyper-V hosts, `bdfu-hv01` and `bdfu-hv02`, running Windows Server 2025 Datacenter Evaluation (Server Core) as
VMs in the test vCenter (ESXi 7.0.3, `nestedHVEnabled`). The guest is `hv-win01`, a Windows Server 2025 Core Gen2 VM:
2 vCPU, 2 GB, a 40 GB dynamic VHDX on SCSI, NAT switch. Scripts were run on the host as the local Administrator.

## H0: lab

- **Hosts:** the unattended install from an answer ISO takes about 20 minutes to a host with Hyper-V running. It
  installs Hyper-V, Failover-Clustering and Multipath-IO, then restarts. The WIM image names are `SERVERSTANDARDCORE`,
  `SERVERSTANDARD`, `SERVERDATACENTERCORE` and `SERVERDATACENTER`; the answer file selects
  "Windows Server 2025 SERVERDATACENTERCORE".
- **Guest:** applied from `install.wim` with DISM into a GPT VHDX, made bootable with `bcdboot`, and given an `unattend.xml`
  with a static address. This takes 212 s. PowerShell Direct reaches the guest a few minutes later, and every
  integration service reports OK, VSS included.
- **Stability:** the nested host bugchecked twice (0x139, KERNEL_SECURITY_CHECK_FAILURE) during the H1 run that tried
  every open variant of the disks, including write-capable opens of disks in use. It has run stably since those opens
  were left out (see H1).

## H1: checkpoint and RCT

- **Recovery checkpoint:** `CreateSnapshot` with `SnapshotType` 32768 gives a `Microsoft:Hyper-V:Snapshot:Recovery`
  checkpoint in about 4 s. The settings are `ConsistencyLevel` 1, `GuestBackupType` 2 (copy, so the guest's own backup
  history and logs stay untouched) and `IgnoreNonSnapshottableDisks`. The VM keeps running and writes to a new AVHDX, and
  the parent VHDX is frozen.
- **Consistency:** with the guest's VSS integration service stopped, `ConsistencyLevel` 1 is refused. The job ends in
  state 10 with "Production checkpoints cannot be created" (host event 18016, error 32770). The provider then retries
  with `ConsistencyLevel` 2 and logs a warning. The reference point's own `ConsistencyLevel` reads 2 in both cases, so
  the session records the consistency it asked for, not that property.
- **Reference point:** `ConvertToReferencePoint` belongs to `Msvm_VirtualSystemSnapshotService`; the reference point
  service only has `DestroyReferencePoint`.
  - It takes under a second. The checkpoint is gone afterwards and the AVHDX merges in the background (host events
    19070 and 19080).
  - The reference point has `ReferencePointType` 2 and one `ResilientChangeTrackingIdentifiers` entry per disk, in the form
    `rctX:<guid with colons>:<8 hex digits>`. Its `VirtualDiskIdentifiers` read `Microsoft:<VM id>\<disk instance>\0\0\L`.
  - The RCT id equals the most recent id that `GetVirtualDiskInformation` (`CHANGE_TRACKING_STATE`) reports for the
    frozen parent while the checkpoint exists.
- **Querying changes:** `QueryChangesVirtualDisk` works only on the frozen parent while the checkpoint exists. The
  disk must be opened with `OPEN_VIRTUAL_DISK_VERSION_2`, `ReadOnly` = TRUE and access mask NONE.
  - Every `GET_INFO` open is refused with ERROR_ACCESS_DENIED, whether version 1 (also with `NO_PARENTS`), version 2
    `GetInfoOnly` or version 3 `GetInfoOnly`.
  - The live AVHDX and the merged disk after conversion are refused the same way.
  - The agent never opens a disk that is in use in any other way.
- **Change sizes:** guest file writes of 200, 50, 10 and 20 MB were reported as 211, 110, 65 and 64 MB in 45 to 58
  ranges. The extra comes from NTFS metadata and other guest activity.
- **Older ids:** ids of reference points that were already destroyed are still answered. For example, changes since
  the ids of backups 1 and 2 were reported after both reference points had been destroyed. The change history lives in
  the disk's `.rct` file, not in the reference points. The provider keeps only the newest reference point per VM. Quick
  rollback can ask for the changes since the restore point's id, and falls back to the hash compare when the id is
  refused.
- **Unknown id:** refused with 0xC03A0030, which starts a new epoch.
- **The VM's own checkpoints:**
  - A standard checkpoint taken and deleted between two backups does not disturb the query: a 20 MB write was reported
    as 64 MB.
  - With a standard checkpoint still present, the recovery checkpoint's frozen parent is the user's AVHDX, a
    differencing disk. The query on it with the previous id works (23 MB for a 20 MB write). Reading must therefore
    follow the differencing chain: the frozen file and its parents, all read-only.
- **Disk grown online:** a disk grown by 2 GB with `Resize-VHD` while the VM runs reports the whole new area as changed
  (2.16 GB in 43 ranges). The provider still starts a new epoch on any size change, as the other platforms do.
- **Live migration:** in H5.

## H2: reading

A small tool on `Backdafuckup.Vhdx` read each disk with our `VhdxChain` and printed SHA-256 per GiB and over the whole
virtual disk. Windows read the same file mounted read-only (`Mount-VHD -ReadOnly`, raw `\\.\PhysicalDriveN`).

- **Dynamic VHDX:** the 45 GB disk (8 GB allocated in 6 extents, 32 MB blocks) was read from the frozen parent while the
  VM ran and from a copy of it. Our reader on both and Windows on the copy gave the same hash.
- **Differencing chain:** two standard checkpoints froze the first AVHDX. Copies of it and its parent were made, and
  the copy's parent path was set with `Set-VHD`. Our reader followed the parent locator to the copy, and its hash
  equals the one Windows gives for the mounted AVHDX. The AVHDX uses 2 MB blocks and the base VHDX 32 MB. Both carry
  the same virtual disk id, which therefore serves as the stable `SourceDiskId`.
- **Reading while the VM runs:** a plain `FileStream` read of the frozen parent (`FileShare.ReadWrite | Delete`) works.
  `OpenVirtualDisk` with read access works too. Nothing has to be attached.
- **Throughput:** about 140 MB/s for both our reader and Windows while hashing, because single-threaded SHA-256 over
  45 GB was the limit. Without hashing, our reader read the 8 GB allocated in 4 s, with 8 requests at a time and partly
  from the host's cache. Copying the 8 GB file took 19 s.
- **Decision:** the host agent reads the frozen file (chain) itself with our reader. A virtdisk attach is not needed.

## H3: restore

- **Writer:** the tool wrote the allocated extents of the copy from H2 into a new VHDX with our `VhdxWriter`, as a restore
  would. That is 8 GB in 16 s (489 MB/s, 8 requests at a time), giving 3,592 blocks of 2 MB and a 7.5 GB file, because
  all-zero chunks stay unallocated.
- **Windows accepts it:** `Get-VHD` reads a dynamic VHDX with the right size, block and sector sizes and the new disk id.
  `Test-VHD` returns True. Windows reads the file mounted read-only with the same SHA-256 as the source.
- **DefineSystem:** a VM was defined through WMI only:
  - `DefineSystem` with `VirtualSystemSubType` `Microsoft:Hyper-V:SubType:2` and a `ConfigurationDataRoot`;
  - `ModifyResourceSettings` for memory and processors;
  - `AddResourceSettings` for a SCSI controller, a synthetic disk drive, the VHD and an unconnected synthetic NIC, each
    from the resource pool's default settings (`Msvm_SettingsDefineCapabilities`, `ValueRole` 0).
- **The defined VM:** it is configuration version 12.0, with Secure Boot on and the Microsoft Windows template. Hyper-V
  put the SCSI disk first in the boot order without being asked. The VM booted from our VHDX, and the guest answered
  over PowerShell Direct after 57 s.
- **Removal:** `DestroySystem` removes the VM.

## H4: instant recovery

The Windows iSCSI Target Server role stood in for the agent's own loopback target. It served a copy of the VHDX from H3
to the host's own initiator. The agent's target is tested live in Task 8.

- **Loopback:** the target server listens on the host's addresses, not on 127.0.0.1. Discovery on 127.0.0.1 found
  nothing; discovery on the host's own address works. The agent's target may bind wherever it likes, but the host
  initiator logs in to an address the target actually listens on.
- **Pass-through boot:** the LUN is taken offline on the host (`Set-Disk -IsOffline`) and attached to a new Gen2 VM as
  a physical disk on SCSI 0:0 as the first boot device. The guest answered after 46 s.
- **Online switch:** none is possible. In the saved state, Hyper-V refuses to remove or change a physical disk drive
  ("Cannot remove device 'Physical Disk Drive' … because it is in a saved state"). Storage live migration does not
  cover pass-through disks, and a VM with a pass-through disk cannot take checkpoints.
- **Switch with a clean shutdown:** shut the guest down (`Stop-VM` without `-TurnOff`, 2 s for the idle guest), log
  out of the LUN, replace the physical disk with the VHDX on the same SCSI slot, set it as the first boot device, and
  start. The guest answered 55 s after the shutdown began. A file written on the pass-through disk just before was
  there.
- **Without a clean shutdown:** after the saved state was discarded, the same VHDX did not come back within 10
  minutes. That boot was not investigated further.
- **Decision for Task 8:**
  - "Move to production" copies into VHDX files in the background while the VM runs, then shuts the guest down
    cleanly, copies the blocks written since, swaps the disks and starts the VM. Downtime is about a minute.
  - A guest that cannot be shut down cleanly (no integration services) is refused, with the reason shown.
  - The console says that an instantly recovered VM has no checkpoints, so no backups, until it is moved.

## H5: failover cluster

- **Cluster:** a workgroup cluster of both hosts on Windows Server 2025.
  - Preparation: a primary DNS suffix on both nodes, hosts entries, the same local Administrator password,
    `LocalAccountTokenFilterPolicy` 1, and WinRM trusted hosts.
  - `New-Cluster -AdministrativeAccessPoint DNS -NoStorage` took 21 s. The cluster address came from DHCP.
  - Live migration uses certificate authentication (type 4). The hosts made their self-signed certificates themselves
    when the cluster formed. Without a domain, event 22052 says live migration needs a domain, but the cluster turns it
    on anyway.
- **Shared storage:**
  - The iSCSI Target Server on a cluster node stops serving its standalone targets as soon as the node joins a cluster
    (event 74: "existing iSCSI Target and Virtual Disk objects that were created in standalone mode are no longer
    accessible"). Both nodes lost their disks.
  - The CSV therefore comes from a small nested VM on hv01 that is not clustered and runs the target role. hv02 reaches
    it through a NAT port mapping on hv01. That gives a 1 GB disk witness and a 60 GB CSV at
    `C:\ClusterStorage\Volume1`.
  - The agent's own loopback target for instant recovery is its own code, not this role, so this does not affect it.
- **Moving the guest onto the CSV:** `Move-VMStorage` moved the configuration, the VHDX and its `.rct` and `.mrt` files
  onto the CSV while the VM ran. Only the following cluster update failed, and
  `Update-ClusterVirtualMachineConfiguration` afterwards succeeded. The RCT history survived the move: changes since an
  id from before the move were answered (870 MB in 520 ranges).
- **Live migration:**
  - The first attempt was refused because the destination's internal switch counts as disconnected (event 21145).
  - With the lab NIC set to `NotMonitoredInCluster`, the migration to hv02 took 8 s. This applies only to the lab's
    internal NAT switch.
- **Owner lookup:** in `root\MSCluster`, each `MSCluster_Resource` of type "Virtual Machine" carries the VM id in
  `PrivateProperties.VmID`. Its `MSCluster_ResourceGroup` is associated with the owner `MSCluster_Node`. That reported
  hv01 before the migration and hv02 after it.
- **Backup after the migration:**
  - The reference point taken on hv01 is listed on hv02, because it travels with the VM's configuration.
  - The backup on hv02 made a recovery checkpoint of the VM on the CSV. It asked for the changes since hv01's id and got
    68 MB in 83 ranges after a 50 MB write.
  - RCT continues across live migration; nothing has to start over.

## Decisions for the implementation

- **Checkpoint (C):**
  - The checkpoint is a recovery checkpoint with `ConsistencyLevel` 1 and `GuestBackupType` 2.
  - If it is refused, the provider takes one with level 2 and logs a warning naming the guest's VSS integration service.
  - The session stores the consistency it got, not the reference point's property.
- **Changes (C):**
  - The query runs on the frozen file of the checkpoint, opened with OPEN_VIRTUAL_DISK_VERSION_2 and ReadOnly = TRUE.
  - The token holds the reference point id and the RCT id per disk.
  - 0xC03A0030 (no change tracking data for the id) or a changed size starts a new epoch.
  - Superseded reference points are destroyed after the commit; their ids stay usable for rollback while the `.rct`
    history has them.
- **Reading (C):** the host agent reads the frozen file and its differencing parents with `VhdxChain`, 8 requests at a
  time, from the VM's own folder or CSV path. There is no attach.
- **Restore (D):**
  - `VhdxWriter` writes the disks.
  - The VM is created with `DefineSystem` plus `AddResourceSettings` from the pool defaults, and Hyper-V sets the boot
    order itself.
  - Quick rollback asks RCT for the changes since the restore point's id and falls back to the hash compare.
- **Clusters (E):**
  - The owner node comes from `root\MSCluster`. Every node needs the host agent, because the owner changes with live
    migration and the next backup simply runs on the new owner.
  - A restore into the cluster places the VM on a CSV and adds the clustered VM role.
- **Instant recovery (F):**
  - The VM boots from pass-through disks behind the agent's loopback target.
  - "Move to production" ends with a clean guest shutdown, the last dirty blocks, the disk swap and a start. There is
    no online switch for pass-through disks.

## Host agent scripts on the lab (Task 4, 2026-12-13)

The Hyper-V module's PowerShell scripts (`WindowsHyperVHost`) ran unchanged on both nodes:

- **Facts:** the cluster `bdfu-hvc` with both nodes, and the CSV from `Win32_Volume` (file system `CSVFS`) with its
  label, size and free space. The node FQDN comes from the primary DNS suffix.
- **VMs:** each node lists only the VMs registered on it; `hv-win01` reported as clustered with owner `BDFU-HV02` from
  `root\MSCluster`, its VSS integration as working (`Msvm_VssComponent`), BIOSGUID, Secure Boot template and disk key
  `scsi0:0`.
- **Checkpoint:** level 1 granted. Renaming the recovery checkpoint through `ModifySystemSettings` works, so our
  checkpoints carry our name. The frozen file was found as the parent of the VM's new AVHDX on the CSV, and the
  checkpoint was removed again with `DestroySnapshot`.
- **Artifacts:** reference points have no `CreationTime`; their VM comes from the associated `Msvm_ComputerSystem`.
- **New VM:** `New-VM` plus the disk, NIC and firmware cmdlets gave a Gen2 VM with Secure Boot, the template, the
  restored disk as first boot device and an unconnected NIC. `remove` took the VM away and left the disk.
- **Restore parts (Task 6):** the host facts list the host's own volumes (C: on a node; a CSV has no drive letter
  and is listed only as CSV) and its virtual switches. The VM list carries each disk's sector sizes (512/4096 on the
  lab). A new VM got the BIOS GUID it was given (`ModifySystemSettings` on the realized settings right after
  `New-VM`), a static MAC and a NIC without a switch. `Rename-VM` renamed it, and the `delete` state removed the VM
  and its disk file, leaving other files in the folder alone.

## Still open for the live run (Task 11)

- A Linux guest (Gen2) for the Hyper-V VSS daemon path, and a crash-consistent checkpoint without integration
  services.
- The agent's own loopback target as the pass-through disk (Task 8).
