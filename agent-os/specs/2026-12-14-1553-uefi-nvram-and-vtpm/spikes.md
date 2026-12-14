# Spike results (Task 2)

Lab: the test vCenter (vSphere 7.0.3), a test folder and resource pool of our own, VM version `vmx-19`. The XCP-ng
lab pool (XCP-ng 8.3). The nested Hyper-V hosts `bdfu-hv01` and `bdfu-hv02` (Windows Server 2025) with the guest
`hv-win01`. Every VM the spikes created was deleted again, and the datastore listing showed no folders left behind.

## V1: NVRAM upload into a new VM (vSphere)

- **Steps:** `CreateVM_Task` for an EFI VM without disks (1 vCPU, 128 MB). Before the first power-on, the NVRAM of
  another EFI VM was uploaded through the datastore HTTP interface (`PUT /folder/...`). Then power-on and a console
  screenshot.
- **Name:** right after `CreateVM_Task`, `config.extraConfig["nvram"]` already reads `<name>.nvram`, but the file does
  not exist yet. The folder holds only the `.vmx` and `.vmsd`. Uploading under exactly that name is enough: no
  `extraConfig` change is needed.
- **Result:** the VM started with the uploaded file (`layoutEx` lists it at the uploaded size, 270,840 bytes). The
  firmware's boot manager showed the boot entries of the *source* VM, so the variables came across. A fresh NVRAM shows
  only the generic entries.
- **Decision:** the restore writes the backed-up NVRAM under the name from `extraConfig["nvram"]` (fallback
  `<vmx name>.nvram`) after `CreateVM_Task` and before the first power-on. With replace mode, the same happens after the
  old VM is gone and the new one is created.

## V2: encrypted VM with vTPM, re-registered from a copy (vSphere)

- **Source VM:** `CreateVM_Task` with `firmware=efi`, Secure Boot on, a `VirtualTPM` device and
  `crypto=CryptoSpecEncrypt` with the native key provider and an **empty** `keyId`. The VM is encrypted at once
  (`config.keyId` set), and the vTPM has two endorsement key certificates. One power-on and power-off cycle wrote its
  `.nvram`.
- **What the files hold:** the `.nvram` downloads as ciphertext (header `ENCOBJBE`, 299,008 bytes). The `.vmx` carries
  `encryption.keySafe`, `encryption.data`, `vtpm.present`, `vtpm.ekCSR` and `vtpm.ekCRT`. Both files download through
  `GET /folder/...` with the test account, without decryption.
- **Copy:** the `.vmx` was written into a new folder, without `displayName`, `vc.uuid`, `uuid.location`,
  `migrate.hostLog` and `sched.swap.derivedName`, and with a new `displayName`. The encrypted `.nvram` was copied beside
  it unchanged. Then `RegisterVM_Task` into the test folder and pool.
- **Result:**
  - The copy registers as encrypted (`config.keyId` set), and its vTPM shows the **same endorsement key certificates**
    as the source.
  - Power-on succeeded without a question and without a key error. The firmware came up, which needs the decrypted
    NVRAM: on ESXi, the vTPM state lives in that file.
  - So path 1 (original key material) works as long as the key provider still has the key.
- **Not yet shown:** that a value stored *inside* the TPM survives, because the spike VMs had no operating system. This
  moves to runbook Q (a Windows VM with BitLocker on a vTPM, restored by path 1, must unlock without the recovery key).
- **Side note:** `GET` of the copy's `vmware.log` right after power-off returned HTTP 500. The restore does not need
  that file; the session log uses the task result.
- **Decision:**
  - Path 1 builds the new `.vmx` from the backed-up one rather than from scratch. It drops the identity lines above,
    sets the new name, and points `nvram` at the uploaded file.
  - The new folder gets the `.vmx` and the encrypted `.nvram`, then the VM is registered.
  - When vCenter still asks "moved or copied", the restore answers "copied" (new BIOS UUID and MAC addresses, as a
    normal restore does).
  - The disks are attached afterwards by a reconfigure. Encrypted VM homes also need the disks encrypted, which uses
    the same key provider (`CryptoSpecEncrypt` per disk).
  - Superseded by V2b, which needs neither the whole `.vmx` nor a disk reconfigure.

## V2b: only the encryption and vTPM lines (vSphere)

- **Steps:**
  - A source VM as in V2 (encrypted, vTPM, one power cycle).
  - A target VM created the way a restore creates it today: EFI, Secure Boot, no vTPM, not encrypted.
  - `UnregisterVM` of the target. Its `.vmx` was downloaded, and its own `encryption.*` and `vtpm.*` lines (there were
    none) were replaced by the source's five lines: `encryption.keySafe`, `encryption.data`, `vtpm.present`,
    `vtpm.ekCSR` and `vtpm.ekCRT`.
  - The `.vmx` was uploaded again, and the source's encrypted `.nvram` was uploaded under the target's NVRAM name from
    `extraConfig["nvram"]`. Then `RegisterVM_Task` with the same path, folder and pool.
- **Result:**
  - The target registered as encrypted, with the source's endorsement key certificates.
  - It powered on without a question and showed the firmware. ESXi rewrote the `.vmx` on power-on (31 lines grew to
    6,815 bytes).
- **Decision (path 1):**
  - The firmware state keeps exactly these five `.vmx` lines.
  - The restore creates the VM and restores the disks as today. Before the first power-on it unregisters the VM and
    merges the five lines into the new `.vmx`. It then uploads the encrypted `.nvram` under the new name and registers
    the VM again in the same folder, pool and host.
  - If vCenter asks "moved or copied", the restore answers "copied".
  - The disks stay unencrypted, as restored: vSphere needs only the VM home encrypted for a vTPM.
  - If the key provider cannot serve the key, the registered VM stays locked (`runtime.cryptoState` `locked`). The
    restore then unregisters it and puts back the plain `.vmx`, and path 2 follows.

## X1: NVRAM in `export_metadata` (XCP-ng)

- **Live check not possible on 2026-12-14:** the pool root password in the lab settings is out of date, and the Xen
  Orchestra account sees only the lab VMs. Two of them use UEFI (Secure Boot off, no vTPM).
- **Source review** (xapi `ocaml/xapi/export.ml` and `import.ml`, LGPL):
  - `export_metadata` writes the full VM record (`API.rpc_of_vM_t`), which includes the `NVRAM` field.
  - `import_metadata` builds the VM with `VM.create_from_record` from that record. The import code adjusts memory,
    vendor device, protection policy, version, appliance, HA priority and platform keys, but it does **not** clear the
    `NVRAM`.
  - So the UEFI variables already travel with every XCP-ng restore point and come back on restore.
- **Decision:**
  - No `VM.get_NVRAM` / `VM.set_NVRAM` calls.
  - A test in the Xen fake pins that the metadata goes to `import_metadata` unchanged.
  - The restore point details read the firmware line from the metadata.
  - Runbook Q confirms live, with a UEFI + Secure Boot VM in the lab pool.

## X2: vTPM contents (XCP-ng)

- **Source review:**
  - `export_metadata` also exports every `VTPM` of the VM unless the caller excludes the device type. Its record
    carries `content`, the TPM state read with `Xapi_vtpm.get_contents`.
  - `import_metadata` creates the vTPM again, sets `is_protected` and writes the contents back with
    `Xapi_vtpm.set_contents`.
  - Our backup calls `export_metadata` without `excluded_device_types`, so for a VM with a vTPM the TPM state should
    already be in the metadata blob.
- **Consequences:**
  - The restore warning "TPM contents are not part of the backup" is probably wrong for XCP-ng. It is replaced once
    runbook Q shows the contents survive (BitLocker without the recovery key).
  - The metadata blob then holds TPM secrets. It is stored like the disk data, so it is encrypted when the repository
    or the copy target is encrypted. The manual says so, and the restore point details show "vTPM: contents saved".
  - Open: whether `VM.snapshot` copies the vTPM on XCP-ng 8.3. The backup exports the metadata of the snapshot. If the
    snapshot has no vTPM, the backup exports the vTPM records from the VM itself and merges them in. Runbook Q decides.

## H6: guest state file (Hyper-V)

- **First look (2026-12-14, read-only):**
  - `hv-win01` (configuration version 12.0, created from the `MicrosoftWindows` Secure Boot template, no vTPM) keeps its
    guest state in `Virtual Machines\<VM id>.vmgs` (4,194,816 bytes).
  - Inside the guest, the db holds both the Windows Production PCA 2011 and the Windows UEFI CA 2023, and the KEK holds
    the KEK CA 2011 and the KEK 2K CA 2023. `AvailableUpdates` is 0, and the boot manager on the system disk is still
    signed by the PCA 2011.
- **Method:**
  - In `hv-win01`, a test UEFI variable (non-volatile, own vendor GUID) was written as a marker. Then a checkpoint was
    taken.
  - Every clone VM below boots a differencing disk on the frozen parent VHDX, has no network, and was turned off after
    the check. The checks ran over PowerShell Direct.
- **Reading:** both the checkpoint's `Snapshots\<checkpoint id>.vmgs` and the running VM's own `.vmgs` open read-only
  (share read/write) while the VM runs. No write-capable open is needed.
- **A, guest state replaced:** `New-VM` already creates the new VM's `.vmgs` (4,194,816 bytes) before the first start.
  Overwriting it with the checkpoint's copy works. The clone booted with the marker present, Secure Boot on, and the
  same firmware boot entries.
- **B, control with a fresh guest state:** no marker. Secure Boot is on, and the db holds the CA 2023 and the PCA 2011,
  the KEK the KEK 2K CA 2023. So the `MicrosoftWindows` template of this Windows Server 2025 host already carries the
  2023 certificates.
- **vTPM:**
  - B got a vTPM with a new local key protector; its endorsement key (EK) hash was noted.
  - **C:** a new VM got B's key protector bytes (`Set-VMKeyProtector -KeyProtector`), `Enable-VMTPM`, and B's `.vmgs`.
    It booted with B's UEFI variables, but with a **different EK**: the TPM contents were not carried over.
  - **D:** the same with a new key protector. It also booted with B's UEFI variables and a different EK.
  - **E:** `Export-VM` of B without its disk (`.vmcx` 41 KB, `.vmgs`, `.vmrs`), then `Import-VM -Copy -GenerateNewId`.
    It booted with **B's EK**, so the TPM contents survived, with a new VM id.
  - **F:** the same import keeping the id. Also B's EK.
  - **G:** the same export imported on the other host, which lacks the local guardian of hv01. The import succeeds, but
    the start fails with "The key protector could not be unwrapped. Details are included in the
    HostGuardianService-Client event log."
- **Decisions:**
  - **No vTPM:** the backup keeps the checkpoint's `.vmgs`. The restore defines the VM as today and overwrites the new
    `.vmgs` before the first start. UEFI variables, boot entries and Secure Boot keys come back.
  - **vTPM:** the TPM contents need the VM's own configuration (`.vmcx`), not just its key protector. How the backup
    gets it is decided by the export tests below.
    - The restore imports the configuration with a new id (`Compare-VM`/`Import-VM -Copy -GenerateNewId`, in WMI
      `ImportSystemDefinition` with `GenerateNewSystemIdentifier`). It removes the disks the report misses, then sets
      name, disks, networks and memory as today.
    - That works on hosts that hold the original local guardian (the same host, or hosts that share the guardian
      certificates).
    - Elsewhere, the restore detects the unwrap failure before the start. It then falls back: a new key protector, the
      `.vmgs` replaced as without a vTPM (UEFI variables kept, TPM contents lost), and a warning naming BitLocker
      recovery.
- **Export tests (how the backup gets the configuration):**
  - **Checkpoint as the source** (`ExportSystemDefinition` with `SnapshotVirtualSystem`, `CopyVmStorage` false): it
    still copied the whole disk (11.9 GB, 55 s). With `ExcludedVirtualHardDisks` set, the call returns 32773 (invalid
    parameter). Not usable.
  - **Powered-off VM, no disks, no checkpoints:** 0.7 s, giving `.vmcx` (41 KB), `.vmgs` and `.vmrs` (72 KB).
  - **Combination:** the current definition plus the checkpoint's `.vmgs` (copied over the exported one), imported with
    a new id. This booted with the TPM's endorsement key and the UEFI variables of the checkpoint. So the
    configuration does not need to come from the same moment as the guest state.
  - **Running VM:** the default export writes the memory state (`.vmrs` 1.1 GB). `CaptureLiveState` 0 or 2 avoids that
    (49 KB, 6 to 9 s).
  - **Do not export a running VM.** Each of those live exports left a differencing disk in the VM's chain that no
    checkpoint owns. After that, deleting checkpoints no longer merged anything ("a disk merging is pending").
    Repairing it took a shutdown, `Merge-VHD` into the base disk, and re-attaching the base disk. On a clustered VM,
    `Update-ClusterVirtualMachineConfiguration` failed once and was run again by hand.
  - **A running VM's own `.vmcx`, copied read-only:** `Compare-VM` accepts it but the import then wants the running
    VM's `.vmrs`, which holds its memory (2 GB). Not usable.
  - **The checkpoint's own files, copied read-only:** `Snapshots\<checkpoint id>.vmcx` (47 KB), `.vmgs` and `.vmrs`
    (45 KB) were put into a `Virtual Machines` folder. `Compare-VM -Copy -GenerateNewId` reported only the missing
    disk; after removing the disk, `Import-VM` created the VM with the checkpoint's processors, memory, Secure Boot
    setting and network. No export call and no extra checkpoint are needed.
  - **Decision:** the backup copies these three files of the recovery checkpoint it already takes, read-only, before
    the checkpoint becomes a reference point. The restore imports them as above for VMs with a vTPM. VMs without a
    vTPM keep today's way (define the VM, then overwrite its `.vmgs`).
  - **Still to confirm live (runbook Q):** a running vTPM VM restored from its recovery checkpoint's files keeps its
    endorsement key. The export tests showed the key material sits in the `.vmcx`, and the checkpoint's `.vmcx` is a
    copy of it.
- **Lab side effect:**
  - On the clustered `hv-win01`, deleting a checkpoint never started a merge during these tests. That held before and
    after the repair. The disks were merged offline each time.
  - Changing its disk drive reports "The Update-ClusterVirtualMachineConfiguration command could not be completed",
    but the change itself goes through, and running the command by hand succeeds.
  - Its cluster resources are named `... hv-win01 (2)`. Whether the product's own recovery checkpoints still merge
    (they did at the last backup before the tests) is checked at the next backup.
  - **Secure Boot fallback:** not needed for Windows Server 2025 targets, whose template holds the CA 2023. For older
    hosts it stays on, with the template's certificates unknown. Treat them like vSphere: assume the CA 2023 is missing.
