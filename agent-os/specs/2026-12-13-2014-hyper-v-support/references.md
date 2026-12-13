# References for Hyper-V Support

## Similar Implementations

### vSphere provider

- **Location:** `src/Backdafuckup.VSphere/`; spec `agent-os/specs/2026-11-18-1713-vsphere-provider/`
- **Relevance:** the latest VM platform, and the template for the project split, the console pages and the tests.
- **Key patterns:**
  - A provider plus partial session files.
  - `VSphereBackupSession` handles change tokens, epochs and the full-read reasons.
  - `VSphereRestoreSession` with `.Rollback`. Quick rollback writes back only the changed blocks and keeps or removes a safety snapshot.
  - `VSphereInstantRecovery`.
  - `FakeVcenter` and `FakeVsphereLab` in `tests/Backdafuckup.Testing/Vim/`.
  - `ApiIntegrationTests.VSphere.cs`.

### Xen provider (change tokens that must be released)

- **Location:** `src/Backdafuckup.Xen/XenHypervisorSession.Backup.cs`, `XenBackupSession.cs`
- **Relevance:** `CommitAsync` reduces the snapshot to CBT metadata, and `ReleaseChangeTokensAsync` destroys it when a newer restore point supersedes it. RCT reference points follow the same life cycle.

### Hypervisor abstraction and server touch points

- **Contracts:** `src/Backdafuckup.Core/Hypervisor/IHypervisorProvider.cs`, `Model.cs`, `IInstantRecoveryPlatform.cs`, `VmStorageLocator.cs`
- **Registration:**
  - `Server/Engine/EngineServices.cs` (`HasProvider` blocks);
  - `EngineInfrastructure.cs` (`ConnectionManager.KindOptions`);
  - `ConnectionKinds.cs` (`VmPlatforms`, `Noun`, `Platform`).
- **"Xen or vSphere" checks to centralise:**
  - `Api/InfrastructureEndpoints.cs` (VM disks)
  - `Api/OperationEndpoints.cs` (computer as VM, per-VM settings)
  - `Engine/RestoreSessionRunner.cs` (cross-kind guard, boot fixup, resume)
  - `Api/InstantRecoveryEndpoints.cs`
  - `Engine/DataPaths.cs`
  - `Telemetry/StateMetrics.cs`
  - `Security/ObjectGroups.cs`
  - `Home/HomeService.cs`
  - `Arrays/StorageSystems.cs`
  - `Agents/GuestProcessingService.cs` (platform quiesce)
- **Backup runner:** `Engine/BackupSessionRunner.cs`
  - `FindBaseAsync`;
  - `BackupDiskAsync`, which matches the base disk by `SourceDiskId` and reads the change token;
  - `ReleaseBaseTokensAsync`;
  - reader routing to `IProxyDiskSource`, direct sources and proxy movers.

### Windows proxy agent (the host agent)

- **Location:** `src/Backdafuckup.ProxyAgent/`, `src/Backdafuckup.Proxy/Windows/`, `src/Backdafuckup.Proxy/ProxyDirectDiskBackup.cs`
- **Relevance:** it runs on each Hyper-V host and gets the Hyper-V capability.
- **Key patterns:**
  - WebSocket control channel and capabilities.
  - Data port 9556.
  - Direct sources (`Core/Repository/RepositoryOnProxy.cs`: `DirectSourceKinds`, `DirectDiskSource`).
  - Proxy-to-proxy movers (`Server/Proxies/ProxyMovers.cs`).
  - PowerShell runner (`Proxy/Windows/PowerShell.cs`) and iSCSI setup (`WindowsIscsi.cs`).

### Windows guest agent (reusable parts)

- **Push install over SMB and the service control manager:** `Server/Agents/AgentDeployer.cs`, `Backdafuckup.Smb/RemoteWindows.cs`, `ScmClient.cs`.
- **Loopback iSCSI publish:**
  - `Agent.Core/Publishing.cs` (`PublishTarget`, `CowDisk`, `PublishBlockSource`, `DiskIdentity`, `PublishJournal`);
  - `Agent/WindowsPublishHost.cs`;
  - `Server/Publishing/DiskPublishes.cs`.

  This is the base for instant recovery on Hyper-V.
- **VSS bridge:** `native/bdfu-vss/`.
- **WMI helpers:** `Agent/WindowsHostInfo.cs`.
- **VM to agent matching** by BIOS serial or SMBIOS UUID: `Server/Agents/AgentService.cs` (`VmIdCandidates`). For Hyper-V this uses the VM's BIOSGUID.

### VHD code (the VHDX reader and writer follow its shape)

- **Location:** `src/Backdafuckup.Core/Vhd/VhdFormat.cs`, `Xen/VhdImageWriter.cs`, `Xen/VhdStreamReader.cs`, `InstantRecovery/VhdBaseImage.cs`, `Lvhd/VhdChainReader.cs`

### Console, manual, demo

- **Console pages with kind checks:**
  - `Web/Components/AddPoolWizard.razor`
  - `Pages/Pools.razor`, `Inventory.razor`, `JobEditor.razor`, `RestoreWizard.razor`, `InstantRecovery.razor`
  - kind lists in `Jobs.razor`, `Agents.razor`, `Components/ObjectGroupsPanel.razor`
- **Manual:**
  - `docs/manual/vsphere.md` (chapter template)
  - `requirements.md`, `permissions.md`, `restore-vm.md`, `instant-recovery.md`, `backup-jobs.md`, `proxies.md`, `inventory.md`, `glossary.md`
  - page help under `pages/`
  - German copies under `de/`
- **Tests that check the manual:** `ManualContentTests`, `ManualTranslationTests`.
- **Demo:** `tests/Backdafuckup.Demo/` (`DemoCompany`, `DemoSources`, `DemoSetup`), and screenshots through `scripts/screenshots.sh`.
- **Runbook:** `docs/lab-runbook.md`. Section letter Y is free.

## External Documents

- **Microsoft Learn, Hyper-V WMI v2 classes:**
  - `Msvm_VirtualSystemSnapshotService`
  - `Msvm_VirtualSystemSnapshotSettingData`
  - `Msvm_VirtualSystemReferencePoint`
  - `Msvm_VirtualSystemReferencePointService`
  - `Msvm_VirtualSystemManagementService`
  - `Msvm_ImageManagementService`
- **Microsoft Learn, virtdisk.dll:** `OpenVirtualDisk`, `QueryChangesVirtualDisk`, `CreateVirtualDisk`, `AttachVirtualDisk`.
- **[MS-VHDX]:** the Virtual Hard Disk v2 file format specification (Microsoft Open Specifications).
- **Microsoft's "xHyper-VBackup" sample:** MicrosoftDocs/Virtualization-Documentation, `hyperv-samples/taylorb-wmi`, MIT licence. Read as documentation of the call order; no code copied.
- **Earlier research in this repository:** `research_notes/VMware vSphere integration access/hyperv_comparison.md`.
