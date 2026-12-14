# References for UEFI NVRAM and vTPM

## Similar Implementations

### vSphere backup metadata

- **Location:** `src/Backdafuckup.VSphere/VSphereBackupSession.cs`, the `VSphereConfig` record and where the metadata
  blob is built after the snapshot.
- **Relevance:** the firmware state joins this blob as an optional field.
- **Key patterns:** properties read once with `RetrievePropertiesAsync` right after the snapshot. Failures that do not
  stop the backup become log warnings.

### vSphere VM creation for restores and instant recovery

- **Location:** `src/Backdafuckup.VSphere/VSphereVmSpecBuilder.cs`, `VSphereRestoreSession.cs` (`CreateVM_Task`,
  replace mode), `VSphereInstantRecovery.cs`.
- **Relevance:**
  - The NVRAM must be in place before the first power-on.
  - The vTPM and encryption paths extend the config spec, and the vTPM is left out there today.
  - Instant recovery already warns about vTPMs and refuses encrypted disks.
- **Key patterns:** config spec elements in the XSD order, and checks that collect warnings and problems before
  anything is created.

### Datastore HTTP

- **Location:** `src/Backdafuckup.VSphere/VSphereDatastoreHttp.cs`
- **Relevance:** `PutAsync` already writes files through a host's `/folder` interface. It uses a one-request service
  ticket and the host certificate vCenter reports. `GetAsync` follows the same way.

### Managed proxy VMs (files uploaded next to a VM)

- **Location:** `src/Backdafuckup.VSphere/VSphereManagedProxies.cs`
- **Relevance:** creates a VM, uploads files into its folder and deletes datastore files. It is the template for
  writing the NVRAM and for cleanup on failure.

### XCP-ng metadata export and import

- **Location:** `src/Backdafuckup.Xen/XenBackupSession.cs` (`ExportMetadataAsync`), `XenRestoreSession.cs` and
  `XenInstantRecovery.cs` (`import_metadata`, the vTPM warning), `XenMachineVm.cs` (pool `uefi_certificates`, Secure
  Boot for computers).
- **Relevance:** spikes X1 and X2 decide whether `VM.NVRAM` and vTPMs need handling of their own.

### Hyper-V VM definition

- **Location:** `src/Backdafuckup.HyperV/HyperVMachineConfig.cs` (Secure Boot template), `HyperVRestoreSession.cs`,
  `HyperVHypervisorSession.Instant.cs`, `src/Backdafuckup.Proxy/HyperV/WindowsHyperVHost.cs` (`Set-VMFirmware`),
  `tests/Backdafuckup.Testing/HyperV/FakeHyperVHost.cs`.
- **Relevance:** the guest state file is captured and written back through the host agent.

### File-level reading of restore points

- **Location:** `src/Backdafuckup.Server/FileRestore/` (`FileRestoreMounts`) and the volume readers it uses (FAT for the
  EFI system partition).
- **Relevance:** the Secure Boot fallback reads the boot manager from the restore point without a restore.

### Model

- **Location:** `src/Backdafuckup.Core/Hypervisor/Model.cs`: `VmMetadataBlob`, and `SecureBoot`/`HasVtpm` on the
  backed-up VM.

## External documentation

- **UEFI specification:** authenticated variables and `EFI_VARIABLE_AUTHENTICATION_2`, the attributes
  `TIME_BASED_AUTHENTICATED_WRITE_ACCESS` and `APPEND_WRITE`.
- **Microsoft:**
  - Windows Secure Boot certificate updates (the 2023 CAs and the `AvailableUpdates` servicing);
  - `SetFirmwareEnvironmentVariableEx`;
  - the `SecureBoot` PowerShell module;
  - `Set-VMKeyProtector` / `Enable-VMTPM`.
- **vSphere API reference:**
  - `VirtualMachineConfigSpec.crypto`, `CryptoSpecEncrypt`, `VirtualTPM`, `RegisterVM_Task`;
  - the `Cryptographer.*` privileges;
  - datastore HTTP access (`/folder`).
- **XenAPI reference:** the `VM.NVRAM` field and the `VTPM` class.
