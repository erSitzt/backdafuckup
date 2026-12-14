# Plan: UEFI NVRAM and vTPM in VM backups and restores

## Context

On 2026-12-14 a user restored a Windows 11 desktop template VM (vCenter, ESXi 7.0.3). The copy did not boot:
`vmware.log` showed "SECUREBOOT: Image DENIED".

**Cause.** Windows had swapped the boot manager for one signed by the **Windows UEFI CA 2023**. It had also added that
CA to the db in the VM's NVRAM. Our restore builds the VM from the backed-up configuration, but with a **fresh NVRAM**:
the ESXi 7 defaults, which lack the 2023 CA. The VM also loses its **vTPM** and **VM-home encryption** (a native key
provider).

**Fix on that VM.** The copy was fixed by hand the same day (steps in `shape.md`): Secure Boot off, then the
KEK-2011-signed `dbupdate2024.bin` that Windows ships appended to the db, then Secure Boot on, then a new vTPM with
native-key-provider encryption.

This will hit every Secure Boot Windows VM once the 2023 boot manager is in place. Microsoft is rolling it out now.

**Findings (read-only, 2026-12-14):**
- **vSphere backups** keep the device list, firmware and Secure Boot flag, but not the `.nvram` or `.vmx`.
  `VSphereVmSpecBuilder` explicitly leaves out the vTPM. Instant recovery warns about the vTPM and refuses encrypted
  disks.
- **Encrypted VMs:** downloading an encrypted VM's `.nvram` over datastore HTTP gives ciphertext (header `ENCOBJBE`).
  The `.vmx` carries the wrapped key as `encryption.keySafe` and `encryption.data`. Encrypting a VM home writes a new
  `<name>_1.nvram`.
- **Native key provider:** `CryptoSpecEncrypt` with an *empty* `keyId` works. `GenerateKey` refuses the native key
  provider.
- **XCP-ng:** backup uses `export_metadata`, restore uses `import_metadata`. Whether `VM.NVRAM` (UEFI variables) and
  vTPMs travel with them is unverified. The restore only warns "TPM contents are not part of the backup".
- **Hyper-V:** the restore defines a fresh VM (`DefineSystem` plus Secure Boot template). The guest state file `.vmgs`,
  which holds the UEFI variables and the vTPM, is not backed up.

**How a comparable product does it (public statements and this vCenter's events of 2026-12-14; no vendor names in
committed texts):**
- It reads encrypted VMs *decrypted*, through the vendor's disk library, and needs the key provider to work for vTPM
  VMs.
- Its instant recovery registered the VM from the backed-up `.vmx`/`.nvram` while unencrypted, then encrypted the VM
  home with the key provider (`nvram` renamed to `_1`, keyId set), then took a snapshot and powered on.
- For restore points older than the 2023 Secure Boot update, its documented workaround is turning Secure Boot off.

We may not use that library (licensed SDK). Our datastore HTTP read gives ciphertext, so we keep the wrapped key (path 1
below) instead of decrypting.

**User decisions (2026-12-14):**
- One spec for all three platforms, vSphere first.
- Encrypted VMs come back with their **original key material** where the key provider still has the key. Then TPM
  contents (BitLocker), db and boot entries return. Otherwise they come back with a new empty vTPM and a warning.
- **Fallback** when no usable NVRAM exists and the backed-up boot manager is signed by the CA 2023: create the VM with
  Secure Boot **off** and log a warning with the fix.
- No visuals. References: the providers and the standards console/help-and-hints and docs/manual-style.

## Design

### A. Firmware state in the restore point (all platforms)
- New record `VmFirmwareState` in Core (`src/Backdafuckup.Core/Hypervisor/`). It holds:
  - `Kind` (`vmware-nvram`, `xen-nvram`, `hyperv-vmgs`);
  - the raw bytes;
  - `Encrypted` (bool) and the key provider plus key id;
  - for vSphere encrypted homes, the `.vmx` lines `encryption.keySafe` and `encryption.data`;
  - `HasVtpm`.
- It is stored in the VM metadata blob next to today's configuration, as a new optional field. That means no new
  repository format, and copy jobs, tape, S3 and repository encryption carry it unchanged.
- Old restore points simply have no firmware state.
- **Restore point details** show "UEFI variables: saved (292 KB)" or "not saved", and "vTPM: yes, key provider X".
- A failed read is a warning, never a failed backup.

### B. vSphere
- **Backup:**
  - After the snapshot, read `config.files.vmPathName`, `config.extraConfig["nvram"]`, `config.keyId` and the
    `VirtualTPM` device.
  - Download the `.nvram`, and for encrypted homes also the `.vmx`, from the VM's host through a new
    `VSphereDatastoreHttp.GetAsync` (generic service ticket `httpGet`, host certificate pinned, as `PutAsync` does).
  - The log names the file, its size and whether it is encrypted.
- **Restore, unencrypted source** (new VM, original location with replace, P2V not applicable):
  - After `CreateVM_Task` and before the first power-on, upload the backed-up NVRAM as the new VM's NVRAM file through
    `PutAsync`. Spike V1 decides between writing under the name `CreateVM` set and writing a new name plus `extraConfig
    nvram=`.
  - The log says "UEFI variables (Secure Boot keys, boot entries) restored".
- **Restore, encrypted source with vTPM:**
  - **Path 1, original key:** register the VM from a `.vmx` built from the new VM's configuration plus the backed-up
    `encryption.keySafe`/`encryption.data` and `vtpm.present`, with the backed-up encrypted `.nvram` beside it
    (`RegisterVM_Task`). This needs the key provider to still serve the key. Spike V2 proves it, or picks the cleanest
    variant.
  - **Path 2, fallback:** a new VM with a new empty vTPM and VM-home encryption by the original provider if present,
    else the default one. For a native key provider that is `CryptoSpecEncrypt` with an empty keyId; for KMS it is
    `GenerateKey`. The warning says TPM contents are lost and BitLocker may ask for its recovery key. The Secure Boot
    fallback (E) applies.
  - Without the Cryptographer privileges the restore warns and creates no vTPM.
- **Instant recovery:** place the NVRAM in the IR VM's folder on our NFS datastore before power-on. Encrypted sources
  get no vTPM, as today. The Secure Boot fallback applies.

### C. XCP-ng
- **Spike X1:** check whether `export_metadata`/`import_metadata` carry `VM.NVRAM`.
  - If yes: add a test that pins this behaviour, plus restore point detail and log.
  - If no: read `VM.NVRAM` at backup time into the firmware state, and apply it with `VM.set_NVRAM` before the first
    start.
- **Spike X2:** check whether vTPM contents can be read and written through the public XenAPI on XCP-ng 8.3.
  - If yes: back them up into the encrypted repository and restore them.
  - If no: `VTPM.create` a new one, with the same warning as vSphere path 2.
- **P2V to XCP-ng** (`XenMachineVm`): if the pool's `uefi_certificates` lack the CA 2023 and the computer's boot manager
  needs it, apply the Secure Boot fallback (E). Today it only checks that certificates exist.

### D. Hyper-V
- **Spike H6:**
  - Is the checkpoint's guest state file readable while the VM runs?
  - Does replacing a new VM's `.vmgs` before the first start bring back db and boot entries?
  - How does it behave with a vTPM (key protector, local guardian; same host versus other host)?
  - Does the WS2025 Secure Boot template already contain the CA 2023? Check in hv-win01 with `Get-SecureBootUEFI db`.
- **Backup:** a new host agent command copies the checkpoint's `.vmgs` (path from the snapshot's settings) into the
  firmware state.
- **Restore:** write the `.vmgs` back before the first start (method from H6).
  - If a vTPM's key protector is unavailable on the target: `Set-VMKeyProtector -NewLocalKeyProtector` plus
    `Enable-VMTPM`, with a warning.
  - If the template has the CA 2023, the Secure Boot fallback is not needed on Hyper-V targets.

### E. Secure Boot fallback (restores and IR on all platforms, including computers to VMs)
- **When it applies:** a restore has no usable firmware state, and Secure Boot would be on.
- **What it checks:** read the boot manager from the restore point's EFI system partition through the file-level reader
  already used for file restore (`FileRestoreMounts` and the volume readers). That is
  `\EFI\Microsoft\Boot\bootmgfw.efi`, else `\EFI\Boot\bootx64.efi`. A new Core helper `BootManagerSigner` parses the
  Authenticode signature with `SignedCms` and reports the issuer.
- **Issuer "Windows UEFI CA 2023"**, and the target's default keys do not hold it (vSphere: always assumed; XCP-ng: pool
  certificates; Hyper-V: per H6):
  - create the VM with Secure Boot off;
  - log a warning that names the reason and links to the manual's steps for adding the CA and switching Secure Boot back
    on.
- **Unreadable partition:** Secure Boot stays as backed up, with a note.

### F. Console and docs
- **Restore wizard checks** list the new warnings: vTPM path, Secure Boot off and why. Restore point details show the
  firmware line (A). Hints follow `console/help-and-hints`.
- **Manual (en and de):**
  - `restore-vm.md`: a new section "Secure Boot, UEFI variables and vTPM", including the steps that fixed the desktop
    template VM.
  - `permissions.md`: vSphere Cryptographer privileges, and datastore browse for the NVRAM download.
  - `instant-recovery.md`, `hyper-v.md`, the XCP-ng pages, and the glossary (NVRAM, vTPM, key provider).
- Roadmap entry, README bullet if fitting.
- No vendor names in committed texts.

## Tasks

### Task 1: Save spec documentation
Create `agent-os/specs/2026-12-14-1553-uefi-nvram-and-vtpm/` with:
- `plan.md` (this plan);
- `shape.md` (scope, the incident, findings and the user decisions above);
- `standards.md` (console/help-and-hints, docs/manual-style);
- `references.md` (the files below).

Add a roadmap entry "in progress". Commit.

### Task 2: Spikes (only in the vCenter test folder and our labs)
- **V1/V2 on vSphere:**
  - A small EFI + Secure Boot VM in folder backdafuckup-test, with Windows Server Evaluation, the 2023 boot manager
    applied, and a vTPM with native-key-provider encryption.
  - V1: upload the NVRAM into a new unencrypted VM; it must boot with Secure Boot.
  - V2: re-register the encrypted `.vmx` plus `.nvram` copy in a new folder; it must boot, and the TPM must keep a test
    value (e.g. a TPM NV index or the BitLocker protector).
- **X1/X2** on the bdfu-lab pool with a UEFI + Secure Boot VM.
- **H6** on bdfu-hv01 with hv-win01.
- Results go into `spikes.md` and decide the open variants.

### Task 3: Firmware state in Core and repository
- `VmFirmwareState`, its place in the metadata of the three providers, the API field on restore point details, and
  `BootManagerSigner` with tests:
  - signer of a real 2011- and a 2023-signed `bootmgfw.efi`, as test fixtures from public Microsoft binaries;
  - or synthetic PE files signed by a test CA, if the license is unclear.

### Task 4: vSphere backup and restore
- `VSphereDatastoreHttp.GetAsync`, NVRAM/VMX capture in `VSphereBackupSession`, and upload in `VSphereRestoreSession`
  (new VM and replace).
- Encrypted path 1 and path 2 in a new `VSphereRestoreSession.Firmware.cs`, plus instant recovery.
- Fakes in `tests/Backdafuckup.Testing` (vim fake: files per datastore, `keyId`, `VirtualTPM`, `RegisterVM_Task`).
- Integration tests:
  - NVRAM round trip;
  - encrypted path 1 and path 2;
  - missing privileges;
  - old point without firmware state plus a 2023 boot manager, which gives Secure Boot off.

### Task 5: XCP-ng
- Per X1/X2: a test pinning the NVRAM in the metadata, or `VM.NVRAM` capture and `set_NVRAM`.
- vTPM path.
- The pool-certificate check in `XenMachineVm`.
- Tests in the Xen fake.

### Task 6: Hyper-V
- Host agent command for the `.vmgs` (`IHyperVHost`, `WindowsHyperVHost`, `FakeHyperVHost`).
- Backup capture, restore write-back, and vTPM key protector handling per H6.
- Tests in `ApiIntegrationTests.HyperV*`.

### Task 7: Secure Boot fallback everywhere
- Wire E into restore and IR for the three platforms and for computers to VMs.
- Warnings in the restore checks. Tests per platform.

### Task 8: Console, manual, notices
- Wizard checks, restore point details and hints (bUnit tests).
- Manual en+de as in F (German mirror rules), glossary, README/roadmap.

### Task 9: Lab run and wrap-up
- New runbook section **"Q. UEFI variables and vTPM"**. Rows:
  - vSphere restore of an unencrypted Secure Boot VM with the 2023 boot manager;
  - vSphere restore of an encrypted vTPM VM, path 1;
  - path 2 with the key unavailable;
  - instant recovery;
  - XCP-ng restore with Secure Boot;
  - Hyper-V restore with and without vTPM;
  - an old restore point giving the Secure Boot fallback;
  - computers to VM.
- Full suite, forbidden-word scan, commit, push, CI incl. Windows, deploy when idle.
- Live tests on the deployed test instance, roadmap "done".

## References
- `src/Backdafuckup.VSphere/VSphereBackupSession.cs`: `VSphereConfig` record and metadata blob, around lines 320 and
  880.
- `src/Backdafuckup.VSphere/VSphereVmSpecBuilder.cs`: config spec; vTPM left out.
- `src/Backdafuckup.VSphere/VSphereRestoreSession.cs`: `CreateVM_Task` around line 263; replace mode around line 244.
- `src/Backdafuckup.VSphere/VSphereInstantRecovery.cs`: vTPM and encrypted-disk checks around lines 117–126.
- `src/Backdafuckup.VSphere/VSphereDatastoreHttp.cs`: `PutAsync`, tickets, host pin.
- `src/Backdafuckup.Xen/XenBackupSession.cs`: `ExportMetadataAsync`.
- `src/Backdafuckup.Xen/XenRestoreSession.cs`: `import_metadata` and the vTPM warning.
- `src/Backdafuckup.Xen/XenMachineVm.cs`: pool `uefi_certificates` check.
- `src/Backdafuckup.HyperV/HyperVMachineConfig.cs`, `HyperVRestoreSession.cs`,
  `src/Backdafuckup.Proxy/HyperV/WindowsHyperVHost.cs`: Secure Boot template.
- `src/Backdafuckup.Core/Hypervisor/Model.cs`: `VmMetadataBlob`, `SecureBoot`, `HasVtpm`.
- File restore readers (`FileRestoreMounts`) for reading the EFI partition.
- `shape.md`: the manual fix, step by step.

## Verification
- **Unit and integration tests** per task against the vim, Xen and Hyper-V fakes:
  - NVRAM round trip byte for byte;
  - encrypted path 1 and 2;
  - fallback decisions;
  - `BootManagerSigner` against both CAs.
  - Run with `scripts/test.sh`, then the full suite, then CI green on Linux, Windows and integration.
- **Live on the deployed test instance** after deploy, runbook Q, all in the vCenter test folder and our labs, never on
  production desktops. Each restored VM must reach the Windows logon with Secure Boot on (`vmware.log`: "Image
  APPROVED"). On vTPM path 1, the TPM test value survives. On the fallback, the VM boots with Secure Boot off and the
  warning appears in the session log.

