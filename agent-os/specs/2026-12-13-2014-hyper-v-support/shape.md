# Hyper-V Support — Shaping Notes

## Scope

Back up and restore Hyper-V VMs with the features the other VM platforms have:
- backups with incrementals from Resilient Change Tracking (RCT);
- restore of whole VMs, new or in place, and quick rollback;
- instant recovery;
- standalone hosts and failover clusters with Cluster Shared Volumes (CSV).

Everything that does not depend on the platform works as it does for XCP-ng and vSphere: file restore, SQL and AD through the guest agent, copy jobs, tape, S3, encryption, scale-out repositories, object groups and roles.

## Background

- The roadmap listed Hyper-V as planned with one line. Until now, Windows VMs on Hyper-V could only be backed up from inside, as computers, by the guest agent.
- The README had claimed encryption and immutability as planned although both are done. It was fixed on 2026-12-13, when the question about Hyper-V came up.

## Decisions

- **One spec for everything, including clusters and instant recovery** (user, 2026-12-13).
- **Lab:** up to two Windows Server VMs with nested Hyper-V in the lab folder of the test vCenter (user, 2026-12-13). Both run Windows Server 2025 Evaluation (user).
- **Console:** like vSphere; no separate visuals (user). The Hyper-V pages follow the vSphere pages.
- **References:** the vSphere provider and the Windows agent (user).
- **Host agent:** the Windows proxy agent, extended with a Hyper-V capability (user). It already has:
  - a control channel;
  - the data port;
  - direct sources and proxy-to-proxy movers;
  - repository disks.

  The guest agent would have needed parallel work, a changed-block path and its own data route.
- **Standards:** `console/help-and-hints`, `docs/manual-style` and the integration policy (user).
- **Out of the box:** the server installs the agent on each host and cluster node itself, over SMB and the service control manager, with the connection's Windows account. Nothing has to be run by hand on a host. The install script stays available as an alternative.
- **Windows Server 2016 or later only,** because reference points and RCT start there.
- **Not in this spec:**
  - storage snapshots for Hyper-V (a separate roadmap item: VSS hardware provider and transportable shadow copies);
  - SCVMM;
  - Windows Server 2012 R2;
  - guest operations through PowerShell Direct.

## Public Microsoft APIs (checked on Microsoft Learn, 2026-12-13)

**`Msvm_VirtualSystemSnapshotService.CreateSnapshot`**
- The documented snapshot types are 2 (full) and 3 (disk); 32768–65535 are vendor-specific.
- Recovery checkpoints use type 32768. That value appears only in Microsoft's MIT-licensed sample "xHyper-VBackup" (MicrosoftDocs/Virtualization-Documentation, `hyperv-samples/taylorb-wmi`), not in the class documentation.
- Recovery checkpoints have the `VirtualSystemType` "Microsoft:Hyper-V:Snapshot:Recovery".
- Spike H1 confirms the value on Windows Server 2025.

**`Msvm_VirtualSystemSnapshotSettingData`**
- `ConsistencyLevel`: 1 = application-consistent, 2 = crash-consistent.
- `GuestBackupType`.
- `IgnoreNonSnapshottableDisks`.

**`ConvertToReferencePoint`** (Server 2016+)
- Accepts only recovery checkpoints.
- Turns the checkpoint into an `Msvm_VirtualSystemReferencePoint` and deletes the checkpoint as a side effect.

**`Msvm_VirtualSystemReferencePoint`**
- `ReferencePointType` 2 = RCT based.
- `ConsistencyLevel`.
- `VirtualDiskIdentifiers[]` and `ResilientChangeTrackingIdentifiers[]`. These look like parallel arrays; spike H1 confirms that.

**`Msvm_VirtualSystemReferencePointService`**
- `CreateReferencePoint`, `DestroyReferencePoint`, `ExportReferencePoint`, `ImportReferencePointMetadata`, `RemoveAssociatedData`.

**`QueryChangesVirtualDisk`** (virtdisk.dll, Server 2016+)
- Takes a handle opened with `VIRTUAL_DISK_ACCESS_GET_INFO` and flags `NONE`.
- Returns the changed ranges since an RCT id.

**How Microsoft's sample does incrementals**
- It goes through `ExportSystemDefinition` with `CopySnapshotConfiguration` = 3, `CopyVmStorage`, `BackupIntent` and `DifferentialBackupBase`, not through a client-side RCT query.
- That route is our fallback if spike H2 shows that the frozen parent VHDX cannot be read while the VM runs. No Microsoft document says whether that read is supported.

**Restore**
- `DefineSystem`, `AddResourceSettings`.
- `ImportSystemDefinition`, which gives a planned system.
- `CreateVirtualDisk`, with a VHDX block size of 0 (default), 512 KB or 2 MB.
- The VHDX format itself is the open specification [MS-VHDX].

## What the mapping of the code found

**Backup and restore plug in without changes to the core**
- `IHypervisorProvider`, `IVmBackupSession`, `IVmRestoreSession` and the change-token model fit.
- RCT reference points behave like Xen's CBT metadata: kept per restore point, released when superseded. vSphere's change ids work differently.

**Instant recovery needs a new shape**
- `IInstantRecoveryPlatform` is built around an NFS datastore, and Hyper-V cannot run VMs from NFS.
- The agent's loopback iSCSI publish is the base instead. Today it is used only for SQL publish. It needs:
  - a persistent overlay (it is deleted on close today, with its block map only in memory);
  - direct reads from the repository's proxy;
  - more than one command at a time.

**VHDX is new code**
- There is no VHDX code in the repository. DiskAccessLibrary has VHD and VMDK but not VHDX.
- A reader and a writer are needed, written from [MS-VHDX].

**Nothing in the agents writes whole disks today.** The Windows proxy agent opens block devices read-only, and the guest agent has no bare-metal restore yet.

**Connection kinds are strings in the database,** so `HypervisorKind.HyperV` needs no migration. About fifteen places check for "Xen or vSphere"; the list is in `references.md`.

## Context

- **Visuals:** none, like vSphere.
- **References:** see `references.md`.
- **Product alignment:**
  - `mission.md`: Hyper-V "added later on the same core", hypervisor-agnostic, public APIs only.
  - `tech-stack.md`: Hyper-V through WMI v2, RCT, virtdisk.dll and VSS.

## Standards Applied

- **console/help-and-hints:** the new connection dialog, job, restore and instant-recovery texts.
- **docs/manual-style:** the new Hyper-V chapter, the changed chapters and their German versions.
- **Integration policy (`agent-os/product/tech-stack.md`):** only public, documented Microsoft APIs and the open VHDX specification. Microsoft's sample is MIT-licensed; it is used as documentation, and no code is copied.
