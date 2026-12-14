# Plan: Hyper-V support with the standard features

## Context

The roadmap lists Hyper-V as planned, but only Windows guests on Hyper-V can be backed up today, as "computers" by the agent inside the guest. On 2026-12-13 the user asked for Hyper-V with our standard features, in **one spec**: backup with incrementals, restore of whole VMs, quick rollback, instant recovery, and failover clusters with CSV. Everything platform-independent should work as with the other platforms: files, SQL, AD, copy jobs, tape, S3, encryption, scale-out and roles.

Constraints:
- **Public, documented Microsoft APIs only:**
  - WMI `root\virtualization\v2`;
  - RCT through virtdisk.dll (`QueryChangesVirtualDisk`);
  - the open VHDX specification [MS-VHDX];
  - VSS.

  No vendor libraries, nothing undocumented.
- **Windows Server 2016 or later**, because RCT starts there.
- **Lab:** two nested Hyper-V hosts on Windows Server 2025 Evaluation, in the vCenter test folder (allowed by the user).
- **Console:** the Hyper-V pages follow the vSphere pages.
- **Templates for the code:** the vSphere provider, the Windows agent and the Windows proxy.

## Design

### A. Host agent = the Windows proxy agent with a Hyper-V capability (user decision 2026-12-13)
- **What runs on each Hyper-V host:** the Windows proxy agent (`src/Backdafuckup.ProxyAgent`, `src/Backdafuckup.Proxy/Windows/`). It already has a WebSocket control channel, capabilities, the data port 9556, direct sources, proxy-to-proxy movers and repository disks.
- **New capability `hyperv-v1`:** a Hyper-V module inside the agent.
  - It drives WMI v2 through `System.Management`, behind an interface `IHyperVHost` so that the logic can be tested on Linux with a fake.
  - It calls virtdisk.dll through P/Invoke.
- **Out of the box (user rule: nothing run by hand on proxy nodes):**
  - The server installs the agent on every host or cluster node over SMB/SCM with the connection's Windows account. This reuses `AgentDeployer`, `Backdafuckup.Smb/RemoteWindows.cs` and `ScmClient.cs`, with the proxy package instead of the guest agent.
  - The install script stays available as the alternative.
  - The agent reports what it cannot do itself.

### B. Connection kind `HyperV`
- `HypervisorKind.HyperV`, appended at the end. Kinds are stored as strings, so this needs no migration.
- Address: a standalone host or a failover cluster name, plus a Windows account.
- `ConnectionKinds.Noun`/`Platform`, `EngineServices` registration and `ConnectionManager.KindOptions`.
- The "Xen or vSphere" checks get centralised through `ConnectionKinds.VmPlatforms`. They are listed in the references: `InfrastructureEndpoints` :402, `OperationEndpoints` :97/:1087, `RestoreSessionRunner` :187/:365/:381, `InstantRecoveryEndpoints` :146, `DataPaths` :828, `StateMetrics` :509, `ObjectGroups` :41/:64, `HomeService` :240, `StorageSystems` :339.
- Probe and test: the agent is online on every node, Hyper-V is present, and the account has the rights. Missing parts are listed with host names.
- New project `src/Backdafuckup.HyperV`, split like `Backdafuckup.VSphere`: provider, partial session files, backup session, restore session plus `.Rollback`, instant recovery and inventory. It talks to the hosts only through the host agents.

### C. Backup
- **Checkpoint:** a recovery checkpoint (`Msvm_VirtualSystemSnapshotService.CreateSnapshot`, type 32768, as in Microsoft's MIT sample "xHyper-VBackup"; confirmed in spike H1, see `spikes.md`). The settings are `ConsistencyLevel` 1 and `GuestBackupType` 2 (copy).
  - It is application-consistent through the Hyper-V VSS integration service, the counterpart of the VMware Tools quiesce (`PlatformQuiesce`).
  - If Hyper-V refuses that (no VSS integration service in the guest), the checkpoint is taken again with `ConsistencyLevel` 2, crash-consistent, with a warning.
  - Our guest agent works as today (`IGuestQuiescer`, SQL log backups, AD). Guest and VM are matched through the BIOSGUID (`AgentService.VmIdCandidates`).
- **Changes:**
  - `CommitAsync` turns the checkpoint into a reference point (`ConvertToReferencePoint`).
  - The token kind is `hyperv-rct`; its value holds the reference point id and the disk's RCT id (`ResilientChangeTrackingIdentifiers`).
  - The next run asks `QueryChangesVirtualDisk` for the ranges since that RCT id. It asks on the frozen file of its own checkpoint, opened with OPEN_VIRTUAL_DISK_VERSION_2 and ReadOnly (H1); every other open is refused.
  - `ReleaseChangeTokensAsync` destroys superseded reference points (`DestroyReferencePoint`), as Xen does.
  - An RCT id without change data (0xC03A0030) or a changed disk size starts a new epoch: the allocated areas are read in full, with a reason in the log (`FullReadReasons`).
- **Reading** (decided by spikes H2 and H3): the frozen file of the checkpoint and its differencing parents, read by our own VHDX reader (MS-VHDX: region table, BAT, sector bitmap and differencing chains) while the VM runs. Its results matched Windows bit for bit, so no virtdisk attach is needed.
  - **Server repository:** the host serves the disk as a `Location`, the way HotAdd does.
  - **Repository on a proxy:** the host reads it itself as the new direct-source kind `hyperv-vhdx` (`DirectSourceKinds`, `ProxyDirectDiskBackup`, `ProxyMovers`).
  - Several VMs at once, up to the job's limit; there is no separate limit per host (runbook Y15).
- **Metadata blob:** generation, secure boot template, CPU, memory, disks with controller and slot, NICs with vSwitch and VLAN, and the cluster role.
- **Disk keys:** stable from controller and slot. The `SourceDiskId` is the VHDX's virtual disk id, which stays the same across checkpoints.

### D. Restore and quick rollback
- **Own VHDX writer** (dynamic, 2 MiB blocks), so the agent writes blocks into a file without attaching a disk. Unchanged chunks that are zeros stay unallocated.
- **Restore session:**
  - disks are written through the host agent (`IDiskWriter`/`IDiskBlockWriter`, as the HotAdd restore does);
  - the VM is created through WMI (`DefineSystem`, `AddResourceSettings`);
  - target: host or cluster node, folder or CSV path, vSwitch per NIC, NICs disconnected optional;
  - new VM or in place, with rollback on failure as in `VSphereRestoreSession`.
- **Quick rollback:** the VM is shut down and a safety checkpoint taken. If RCT still answers for the restore point's id (it does after its reference point was destroyed, H1), only the RCT ranges since then are written back. Otherwise the host reads the current disk and writes only chunks whose hash differs. The next backup then starts a new epoch.
- **Computers as Hyper-V VMs (P2V):** the "computers to Xen/vSphere only" guards also allow Hyper-V.

### E. Failover clusters
- **Nodes and owner:** read through WMI `root\MSCluster`, which gives the nodes, the VM roles and the owner node. Each node has its host agent.
- **Backup:** runs on the node that owns the VM at snapshot time. RCT and the reference points continue after a live migration, because the .rct file lives next to the VHDX on the CSV and reference points travel with the VM (H5).
- **Restore into the cluster:** storage on a CSV, then the VM is registered as a highly available role.
- **Inventory:** shows cluster, nodes, CSVs and VM ownership.

### F. Instant recovery
- **Platform interface:** `IInstantRecoveryPlatform` is NFS-shaped today. It is generalised from a "datastore" to "presented disks", with vSphere and Xen unchanged behind it.
- **Presenting the disks:** the host agent presents the restore point's disks through its loopback iSCSI target, reusing `PublishTarget`, `CowDisk`, `PublishBlockSource` and `WindowsPublishHost`.
  - The overlay becomes persistent, with its block map in a journal, so that it survives an agent restart.
  - Blocks are read straight from the repository's proxy where possible.
  - More than one command at a time where the library allows it.
- **The VM** starts from these disks attached as pass-through disks, within minutes.
- **Move to production:** the agent copies into VHDX files in the background. It serves every write, so it knows the dirty blocks. Hyper-V cannot swap a pass-through disk online or in the saved state (H4), so the switch is a clean guest shutdown, the last dirty blocks, the swap to the VHDX on the same SCSI slot and a start (about a minute). Guests that cannot be shut down cleanly are refused with the reason. After that comes stop or discard.

### Out of scope
- Storage snapshots for Hyper-V (a separate roadmap item).
- SCVMM.
- Windows Server 2012 R2.
- Guest operations through PowerShell Direct, because the SMB push install covers reachable guests. Noted for later.

## Tasks

### Task 1: Save spec documentation
Create `agent-os/specs/2026-12-13-2014-hyper-v-support/` with:
- `plan.md`;
- `shape.md` (scope, user decisions of 2026-12-13, API facts from Microsoft Learn);
- `standards.md`: `console/help-and-hints`, `docs/manual-style`, and the integration policy from `tech-stack.md`;
- `references.md`: the vSphere provider, the Windows agent and proxy, publishing, direct sources, `research_notes/…/hyperv_comparison.md` and Microsoft's xHyper-VBackup sample (MIT, documentation only).

Add a roadmap entry "in progress". Commit.

### Task 2: Lab and spikes (vCenter test folder only)
Done on 2026-12-13; the results and the decisions they led to are in `spikes.md`.

- **H0, lab:**
  - Two VMs `bdfu-hv01`/`bdfu-hv02` with Windows Server 2025 Evaluation: 4 vCPU, 12 GB, 150 GB thin each, on a shared datastore, in the lab folder and resource pool of the test vCenter, with nested virtualisation and an address from DHCP.
  - The ISO is uploaded through the datastore. Installation is unattended, then the Hyper-V role and a NAT vSwitch for the guests, so the port group needs no promiscuous mode.
  - Guests: one small Windows Server Core Gen2 and one Debian Gen2 (cloud image converted to VHDX).
  - Credentials go into `~/.config/backdafuckup/hv-lab.env`.
- **H1, checkpoint and RCT:**
  - Type 32768 and application consistency.
  - `ConvertToReferencePoint` and the RCT ids per disk.
  - `QueryChangesVirtualDisk` on which file.
  - Whether an older RCT id still works after `DestroyReferencePoint`, after a live migration, with the VM's own checkpoints, and after a disk resize.
- **H2, reading:** the parent VHDX while the VM runs, our VHDX reader against virtdisk attach. Throughput.
- **H3, restore:** a VHDX from our writer, a VM through `DefineSystem`, and boot.
- **H4, instant recovery:** a loopback iSCSI disk as a pass-through disk, boot from it; which switch to a VHDX is possible while the VM runs.
- **H5, cluster:**
  - A 2-node cluster: the lab AD if reachable, otherwise a WS2025 workgroup cluster.
  - A CSV through the iSCSI Target Server role on hv01.
  - `root\MSCluster` owner lookup.
  - A backup after a live migration.

The results go into the spec and decide the open points.

### Task 3: Kind, connection and provider skeleton
- `HypervisorKind.HyperV`, `ConnectionKinds`, Contracts (`CreateConnectionDto`/`ConnectionDto`, account validation) and DI registration.
- The `VmPlatforms` centralisation (B).
- `Backdafuckup.HyperV` with the provider, probe and test, and inventory (hosts, cluster, CSVs, vSwitches, VMs with BIOSGUID).
- Tests in `ConnectionKindsTests` and a new `Backdafuckup.HyperV.Tests`.

Status 2026-12-13:
- **Done:** `HypervisorKind.HyperV`, `ConnectionKinds` (noun "Hyper-V host", platform "Hyper-V"), the VM platform checks
  that apply to Hyper-V (disk choice, per-VM settings, storage metrics, object groups, home), the probe answering 400
  (no certificate), registration, and `Backdafuckup.HyperV`: the topology (a host by computer or DNS name, a cluster by
  its name with an agent on every node, a single cluster node refused), the connection test, inventory (hosts, VMs with
  lower-case ids and BIOS GUIDs, CSVs), the VM disk list, and `Backdafuckup.HyperV.Tests`.
- **Open:** vSwitches in the inventory, the account check, and the restore, instant recovery and P2V guards (with
  Tasks 6 and 8).

### Task 4: Host agent Hyper-V module
- `IHyperVHost` with WMI v2 (jobs and return codes), virtdisk P/Invoke, the VHDX reader and writer (in Core, testable on Linux), and capability `hyperv-v1`.
- Agent protocol commands: inventory, checkpoint, reference point, query changes, open/serve disk, write disk, define VM, cluster facts.
- Push install on hosts and nodes (A).
- `FakeHyperVHost` in `tests/Backdafuckup.Testing/HyperV/`, with real VHDX files and simulated RCT.

Status 2026-12-13:
- **Done:** contracts in `Core/HyperV` (`IHyperVHosts`, commands, the change token), the `hyperv` message and
  `hyperv-v1` capability, VHDX files under handles (read-only chain or new file, completed on release),
  `WindowsHyperVHost` (PowerShell 5.1 scripts, checked live on both lab nodes; see `spikes.md`), `VirtualDiskApi`,
  `FakeHyperVHost` with cluster, and the tests.
- **Done 2026-12-14:** the push install. `HostAgentDeployer` connects over SMB with a saved Windows credential, creates
  or renews the host's proxy, copies `backdafuckup-proxy.exe` and `enroll.json` (install token, `PrepareSan: false`) and
  starts the service; the agent enrolls from that file at its start. A cluster's other nodes follow as tasks of the same
  agent deployment session (`InstallAgentsDto.HyperVHosts`). Integration test with the SMB fake.

### Task 5: Backup
- Backup session (C) with both data routes, guest processing, the metadata blob, token release and epoch handling.
- Integration tests `ApiIntegrationTests.HyperV.cs`: full, incremental with RCT, new epoch, guest agent, repository on a proxy.

Status 2026-12-13:
- **Done:** `HyperVBackupSession`: the VM found on the node that has it, disk choice (pass-through disks reported and
  left out), the recovery checkpoint (crash-consistent, or quiesced by the integration service when guest processing
  finds no agent, with the warning and fallback of spike H1), the ledger record, frozen files read by the host agent
  (transport `vhdx`, through the tunnel), the allocated areas for full reads, RCT changes with the epoch rules (size,
  another RCT file, no change data), the `hyperv-rct` token, commit to a reference point (deferred on failure), release
  of superseded reference points, crash clean-up and late commit. Tests: full plus RCT incremental, integration service
  with and without VSS, a cluster VM moved between backups, a grown disk and lost change data, connection refusals.
- **Done 2026-12-14, Y8:** our guest agent in a Hyper-V guest, matched by BIOS GUID: application-consistent through the
  agent's VSS. Fixed on the way: among VMs with the agent's UUID the running one wins (a replaced original keeps it),
  and a VM restore reads the target's inventory when it is done (it was stale until a rescan).
- **Done 2026-12-14, repository on a proxy:** direct source kind `hyperv-vhdx`, offered by host agents with a repository
  role (capability `hyperv-vhdx-v1`). The VM's host agent reads the frozen chain itself (transport `vhdx-direct`) into
  the repository it holds, or sends it through the data port of the proxy that holds it (proxy-to-proxy movers). The
  server still computes the RCT changes and full-read reasons. Falls back to the server path with a log line when the
  host agent lacks the capability, refuses the files, or cannot reach the holder's data port (that pair is then not tried
  for a while). Tests: `ApiIntegrationTests.HyperVRepositoryOnProxy.cs`, `ProxyDirectDiskBackupTests` (vhdx cases).
- **Done 2026-12-14, several VMs per host:** three VMs of one host with `MaxParallelVms` 3, through the server and by the
  host agent, overlap on the host (fake host latency) without trouble. No limit per host: checkpoints, conversions and
  change queries are per VM, the host agent runs commands concurrently, and nothing on the host is shared between them.
- **Done 2026-12-14, reference points of unchanged disks (lab finding):** a disk nobody writes to keeps its RCT id, so
  the token `rctId|size` did not tell two backups apart: the old reference point was never released, and releasing it
  later also destroyed the newest one. The token is now `rctId|size|referencePointId` (stored after the commit; the
  manifest keeps the 2-part token), and a release destroys only the reference point it names. 2-part tokens (older
  versions, deferred conversions) still match by RCT id but never destroy the VM's newest reference point. Tests:
  `ApiIntegrationTests.HyperVReferencePoints.cs`, `HyperVTopologyTests`.
- **Open:** SQL Server in a Hyper-V guest (none in the lab guest); the three items above on the lab cluster.

### Task 6: Restore, quick rollback, P2V
- The restore session and rollback (D), and the guards for computers to Hyper-V.
- Tests: new VM, in place, rollback through RCT and through hash compare, and undo on failure.

Status 2026-12-13:
- **Done:** `HyperVRestoreSession` for a new VM and for the original location. The target is the host asked for, else
  where the VM ran. Storages are a CSV or a host's own volume ("HV01|D:\"); each gets a folder named after the VM
  (`make-folder`, _1, _2, … when taken), and the disks go into "Virtual Hard Disks" as dynamic VHDX files written by
  the host agent with the backed-up sector sizes (the virtual disk id kept at the original location). The VM is
  created from the backed-up configuration: on CSVs of a cluster as an HA role, with the BIOS GUID and MACs at the
  original location, and NICs without a switch for a copy whose original exists. The original is shut down and
  renamed, or deleted with its checkpoints and files when asked. A failure removes the VM and files and gives the
  original its name back; crash clean-up goes through the ledger. Inventory and storage state list host volumes and
  vSwitches. Tests: copy, failed define, original location, and the backup after it.
- **Open:** quick rollback, computers as Hyper-V VMs (P2V), and the restore wizard (Task 9).

Status 2026-12-14:
- **Done:** computers as Hyper-V VMs (P2V). `HyperVMachineConfig` builds the VM from the computer's facts: UEFI gives
  generation 2 with every disk on the synthetic SCSI controller (the boot disk at 0:0, which the firmware boots) and the
  Secure Boot template for Windows (or the UEFI CA for other systems); BIOS gives generation 1 booting from IDE 0:0,
  the other disks on SCSI. Memory in whole 2 MiB, CPUs within the generation's limit, synthetic NICs with new MACs and
  without a switch unless asked. The boot fixup also starts `vmbus` and `storvsc` (harmless elsewhere: Plug and Play
  drivers load only with their device). The API, the runner and the wizard offer Hyper-V targets for computers. Not
  live-tested yet: needs an agent backup of a Windows computer on the live test server.
- **Done:** quick rollback. The VM is shut down and a standard checkpoint taken (Checkpoint-VM on the off VM: its
  frozen files keep the content, the VM goes on with new differencing files). Per disk the host agent lists the RCT
  ranges between the restore point's RCT id and the frozen file; without change data (an earlier rollback reset RCT,
  or no token) the frozen chain is read and compared with the restore point in 1 MiB pieces. The changed areas,
  widened to 4 KiB, are written in place into the VM's current AVHDX by `VhdxUpdater` (MS-VHDX: new header first, new
  blocks at the end, partial blocks of a differencing file with sector bitmaps). Then RCT is reset on each written file
  (SetVirtualDiskInformation, change tracking off and on: a new RCT GUID, so the next backup reads fully) and the
  checkpoint removed (merge) unless kept. Any failure before applies the checkpoint. Domain controllers are refused.
  Integration test with the fake host; live-tested on the lab cluster (runbook Y12: RCT and compare, kept checkpoint,
  full read after it, incremental again after the merge).

### Task 7: Failover clusters
- Owner routing, agents on every node, CSV paths, restore as an HA role, inventory.
- Tests with a two-node fake cluster and an owner change between two backups.

Status 2026-12-13:
- **Done:** a cluster connection needs an agent on every node; a backup runs on the node that owns the VM at that
  moment, and RCT continues after a live migration (test). Disks are placed by CSV, restores onto CSVs become HA
  roles, and the inventory shows nodes, VM owners and CSVs.
- **Done 2026-12-14:** a restore onto the fake cluster's CSV (HA role, the cluster's warnings in the log), and the
  first live run on the lab cluster: push install, inventory, full and RCT backups before and after a live migration,
  restores onto a node's volume and onto the CSV (runbook Y1–Y6, with the fixes of `973c51b`).
- **Done 2026-12-14, later:** runbook Y7 (in place on the CSV, the original kept) and the file restore of Y9, after a
  fix: a SYSTEM hive that is not clean (a backup of a running Windows) is read with its logs replayed in memory.
- **Done 2026-12-14, Y10:** a server restart during a backup; the checkpoint removed by the periodic retry. An active
  full now releases the previous point's change tokens (engine, all platforms). Proxy agents name the disks they still
  hold in their hello, and the server releases those no session of its own holds (all proxies: a stale disk blocked
  updates and restarts). Restores keep dynamic memory (minimum and maximum), checked live.
- **Done 2026-12-14, later:** leftovers on Hyper-V whose cleanup failed (no host agent yet at a server start) are
  tried again about 15 s after a host agent connects, not only by the 10-minute retry.
- **Done 2026-12-14, Y8:** restores and instant recoveries keep each network adapter's device id (the first of its
  WMI `VirtualSystemIdentifiers`, backed up with the VM): the guest knew its adapter by it and lost its static IP
  address on a new one. The adapter is added through WMI `AddResourceSettings` with that id; checked live.
- **Done 2026-12-14, Y9 tape:** a tape job wrote a Hyper-V point, and a restore straight from tape made a generation 2
  VM with Secure Boot whose marker file matched. The replaced VM keeps its reference point until it is deleted.

### Task 8: Instant recovery
- The interface generalisation (F) with vSphere and Xen unchanged; their tests stay green.
- Persistent overlay and direct repository reads in the publish code.
- Hyper-V platform: start, move to production, stop or discard, crash cleanup through the ledger.

Detailed design (2026-12-14, from spike H4 and the code that exists):
- **Blocks:** the server serves each disk of the restore point (the same base images the NFS export uses, boot fixups
  included) as an NBD export over a proxy tunnel in the reverse direction: the host agent connects the tunnel and is the
  NBD client (`NbdClient` over the tunnel stream), the server runs `NbdServer` on its end. This works for repositories
  on the server and on proxies alike. A dropped tunnel is opened again by the server's live loop; reads wait for it
  for a while and then fail as medium errors.
- **iSCSI target:** the proxy agent gets its own loopback target (`InstantTarget`: ISCSIServer on 127.0.0.1 on a
  port kept in the instant recovery's state file, only connections of the MSiSCSI process with the host's initiator
  name) and a copy of the TCP owner lookup. The guest agent's `PublishTarget` stays as it is (it also builds for .NET
  Framework 4.8); a shared library was not worth the coupling.
- **Instant disk on the host agent:** a copy-on-write disk over the NBD base with a persistent overlay next to the VM
  (data file plus an append-only map journal, flushed with the guest's flushes), so the overlay survives an agent or
  host restart. It counts the blocks written since a mark, for the move.
- **Start:** present the disks (target, initiator login, disks offline), create the VM with pass-through disks on
  SCSI (Gen2) or IDE/SCSI (Gen1), NICs per mapping, start it. Ledger rows for the presentation and the VM.
- **Live:** the agent refuses self-updates and restarts while instant disks are presented; on agent start it presents
  the overlays it finds again once the server sends their sources.
- **Move to production:** copy every disk into a dynamic VHDX on the chosen volume or CSV while the VM runs, then a
  clean guest shutdown (refused without the shutdown integration service), the blocks written since, log out, swap
  the pass-through disk for the VHDX on the same slot, first boot device, start; the overlay is deleted. A VM on a CSV
  then becomes a clustered role.
- **Stop or discard:** turn the VM off, remove it, log out, delete the overlay.
- **Tests:** the instant disk and journal on Linux; the agent side against `FakeHyperVHost` with the real loopback
  target (the fake host's initiator is the library's iSCSI client); the server side as an integration test with an
  in-process host agent on the tunnels; live as runbook Y13.

Status 2026-12-14: built and tested (agent: `InstantDisk`, `InstantTarget`, `InstantRecoveries`; server:
`InstantRecoverySessionRunner.HyperV`; API: `StorageId` for the start, Hyper-V storage as the migrate target; console:
host, storage, migrate and stop on the Instant Recovery page; manual en+de). A tunnel's end now gets a WebSocket close
from the server, and the agent bounds its wait for it.

Status 2026-12-14, Y13 passed on the lab cluster after these fixes: a reconnect login from the System process (the
kernel's initiator after a broken connection) is accepted when the initiator name matches; the agent's disk list gives
each disk 5 s and leaves out one that hangs (its hello waited 162 s on the instant disk) and times its hello steps; the
server's watch reconnects the disks before it asks Hyper-V for the VM, and an agent connecting wakes the session; an
instant recovery needs only its own host's agent; removing a VM that is gone already succeeds and the detach fails only
if sessions or the portal are left; the switch moves the VM's configuration into its folder on the target storage
(`Move-VMStorage`) before the cluster role is made. The crash part passed too: the server stopped for 30 s while an
instant recovery ran; it resumed, the guest went on without a restart, and its stop left nothing.

### Task 9: Console
- `AddPoolWizard` gets a Hyper-V toggle with address, Windows account and the agent install on the nodes.
- `Pools`, `Inventory` (cluster/nodes/CSV columns), `JobEditor` (consistency text, no transport or proxy select), `RestoreWizard` (host or node, path or CSV, vSwitch per NIC, rollback offer), `InstantRecovery`, `Proxies` (host agents labelled "Hyper-V host").
- Kind lists in `Jobs`, `Agents` and `ObjectGroupsPanel`.
- Field hints and page help per `console/help-and-hints`. bUnit tests.

Status 2026-12-14:
- **Done:** the wizard (address, Windows administrator, host agent install before the connection is added), the
  Virtualization page (no certificates or account; **Install host agents**), Inventory (RCT column, host and switch
  columns), JobEditor (host agent section, no memory, consistency text), RestoreWizard (Hyper-V targets, volumes,
  NIC connection choice), Jobs and ObjectGroupsPanel kind lists, Proxies label. bUnit tests for the wizard and the page.
- **Done since:** quick rollback in the RestoreWizard (safety checkpoint texts).
- **Open:** InstantRecovery, which waits for Task 8.

### Task 10: Manual, README, demo
- `docs/manual/hyper-v.md` plus `de/` (front matter group back-up).
- The Hyper-V sections in `requirements.md` (ports), `permissions.md#hyper-v-account`, `restore-vm.md` (quick rollback on Hyper-V), `instant-recovery.md`, `backup-jobs.md`, `proxies.md` and `inventory.md`.
- Glossary: RCT, recovery checkpoint, reference point. Page help.
- README (Back up bullet, Planned line), roadmap, `THIRD-PARTY-NOTICES` (MS-VHDX, WMI v2 and RCT as specifications implemented from public documents).
- Demo: a Hyper-V cluster in `DemoCompany`/`DemoSources`/`DemoSetup`, and screenshots through `scripts/screenshots.sh`.

Status 2026-12-14:
- **Done:** `hyper-v.md` and its German file, requirements and ports, the glossary (host agent, RCT, recovery checkpoint,
  reference point) and the Virtualization page help.
- **Done later:** the restore-vm, instant-recovery and inventory sections; a Hyper-V failover cluster in the demo and
  five pictures in the chapter (the Inventory and Guest Agents pages now list Hyper-V connections, and the console
  shows Hyper-V's power states).
- **Done since:** the permissions, backup-jobs and proxies sections (host agents on Hyper-V hosts), with the German
  files; README, roadmap and third-party notices.

### Task 11: Lab run and wrap-up
- Runbook section "Y. Hyper-V", with rows:
  - add host and cluster with the automatic agent install;
  - full and RCT incremental backup;
  - application-consistent backup with SQL in the guest;
  - restore new and in place;
  - quick rollback;
  - file restore;
  - copy and tape of a Hyper-V point;
  - backup after a live migration;
  - restore into the cluster;
  - instant recovery with move to production;
  - crash cleanup.
- Run the full suite, scan, commit, push, check CI (including Windows), deploy when idle, update memory, mark the roadmap "done".

## Verification
- Unit and integration tests in every phase, against `FakeHyperVHost` and the VHDX reader/writer round trip (a file written by us read back by virtdisk in the lab spike). Full suite via `scripts/test.sh`, CI green on Linux, Windows and integration.
- Live on bdfu-hv01/hv02 per runbook section Y: backups, restores, rollback, instant recovery and cluster rows, with logs and checks on the hosts themselves. The lab instance of the server is restarted only when no session runs.
