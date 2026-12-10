# References for vSphere without a HotAdd Proxy VM

## Similar Implementations

### vSphere disk reading through HotAdd

- **Location:** `src/Backdafuckup.VSphere/VSphereBackupSession.cs` (`OpenReaderAsync`, `ProxyAsync`, `SnapshotDisks`,
  `GetChangedExtentsAsync`, `ReleaseSnapshotAsync`/`CloseReadersAsync`, `HotAddReader`), `VSphereHotAdd.cs`
  (`ResolveAsync`, `AttachAsync`, `HotAddSlots.Choose`).
- **Relevance:** the new transport is chosen in `OpenReaderAsync`; the frozen file under the snapshot is
  `VSphereSnapshotDisk.FileName`; CBT extents already limit reads.
- **Key patterns:** ledger entries before every change in the vCenter (`VSphereArtifactKinds`), reader disposal on release.

### Pinned HTTP to ESXi hosts

- **Location:** `src/Backdafuckup.VSphere/VSphereGuestOperations.cs` (`UploadFileAsync`), `VSphereProvider.cs`
  (`CreateHostHandler`), `VSphereInventory.GetHostPinsAsync`, `Vim/VimSession.cs`, `Vim/VimTransport.cs`.
- **Relevance:** the precedent for HTTP to an ESXi host with its pinned key; the vim25 session for service tickets.

### Transport choice and fallback

- **Location:** `src/Backdafuckup.Xen/XenBackupSession.cs` (684-776), `src/Backdafuckup.Core/DataMover/Abstractions.cs`
  (`DiskTransportMode`, `DiskReaderOptions`, `IDiskReader`).
- **Relevance:** Automatic / only-X modes and the recorded fallback (`TransportFallback`).

### The proxy reads a source itself (stage 4)

- **Location:** `src/Backdafuckup.Core/Repository/RepositoryOnProxy.cs` (`DirectSourceKinds`, `DirectDiskSource`,
  `DirectSourceUnavailableException`), `src/Backdafuckup.Proxy/ProxyDirectDiskBackup.cs` (`OpenNbdAsync`),
  `src/Backdafuckup.Server/Engine/BackupSessionRunner.cs` (1356-1520, `NbdOnProxiesAsync`, `RunOnProxyAsync`).
- **Relevance:** template for `DirectSourceKinds.DatastoreHttp`.

### Trust anchor and verify mode of the VMFS reader

- **Location:** `src/Backdafuckup.Server/Arrays/ArraySnapshotService.cs` (planning refusal 394-398, verify mode 198-269,
  early release 271-288), `src/Backdafuckup.Server/Arrays/ArrayDiskReaders.cs` (`VerifyAgainstVmSnapshot`),
  `src/Backdafuckup.DataMover/UnchangedRegionCheck.cs`.
- **Relevance:** both the first backup and verify mode read through `IVmBackupSession.OpenReaderAsync`; nothing in the
  VMFS code changes.
- **Tests:** `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.VmfsSnapshots.cs`,
  `ApiIntegrationTests.ArraySnapshots.cs`, `ApiIntegrationTests.DirectSources.cs`,
  `tests/Backdafuckup.Proxy.Tests/ProxyDirectDiskBackupTests.cs`, fakes `FakeVsphereLab`, `FakeVmfsReader`.

### VMDK descriptor and restore through HotAdd

- **Location:** `src/Backdafuckup.VSphere/VSphereVmdkDescriptor.cs` (instant recovery), `VSphereRestoreSession.cs`
  (`DatastoreAsync` finds the datacenter; restore writes through HotAdd).
- **Relevance:** the descriptor for the uploaded template disk; managed proxies for restores.

### Proxy installation and enrollment

- **Location:** `docs/manual/proxies.md` (install token and script), the agent's install script and enrollment endpoint.
- **Relevance:** cloud-init in a managed proxy runs the same installation.

## Background

- `reports/VMware vSphere integration access.md`: VDDK gate, public alternatives (datastore HTTP, HotAdd), throttling
  and locking of `/folder`.
- `agent-os/specs/2026-11-18-1713-vsphere-provider/` and `2026-11-18-1713-storage-snapshot-backup/`.
