# UEFI NVRAM and vTPM — Shaping Notes

## Scope

Restored VMs must boot the way the backed-up VM did. That means:

- the UEFI variables come back: the Secure Boot keys (`PK`, `KEK`, `db`, `dbx`) and the boot entries;
- a vTPM comes back, with its contents where the key provider still has the key;
- an encrypted VM home comes back encrypted.

This covers vSphere first, then XCP-ng and Hyper-V. Instant recovery and computers restored as VMs are included.

## The incident (2026-12-14)

- **What happened:** a user restored a Windows 11 desktop template VM from a vSphere restore point (ESXi 7.0.3,
  hardware version 19). The copy stopped in the UEFI boot manager. Its `vmware.log` showed, for every boot attempt:
  `SECUREBOOT: Signature: 0 in db, 0 in dbx, 1 unrecognized` and `SECUREBOOT: Image DENIED`.
- **The backup itself was fine:**
  - A file-level browse of the restore point showed an intact EFI system partition.
  - Both `\EFI\Microsoft\Boot\bootmgfw.efi` and `\EFI\Boot\bootx64.efi` there were signed by **Windows UEFI CA 2023**
    (intermediate under Microsoft Root Certificate Authority 2010).
- **Why the original booted:** Windows servicing had added the 2023 CA to the db in the VM's NVRAM, then swapped the
  boot manager.
- **Why the copy did not:** our restore created the VM with a fresh NVRAM holding the ESXi 7 defaults, which have only
  the 2011 certificates. In the guest, `Get-SecureBootUEFI db` showed "Windows Production PCA 2011" but not "Windows
  UEFI CA 2023".
- **Encryption and vTPM:** the original also had a vTPM, so its VM home was encrypted by the vCenter's native key
  provider. The copy had neither vTPM nor encryption.
- **The original's own files were no help:** the original was unregistered later that day and its `.vmx`/`.nvram` were
  gone. Even with them, its NVRAM was encrypted (see below).

## How the copy was fixed by hand (for the manual and the fallback warning)

1. **Secure Boot off** (`bootOptions.efiSecureBootEnabled = false`), then power on. Windows starts.
2. **Add the CA from an elevated PowerShell in the guest.** Windows ships Microsoft-signed db updates in
   `C:\Windows\System32\SecureBootUpdates\`.
   - Use `dbupdate2024.bin`. It is signed with **Microsoft Corporation KEK CA 2011**, which the VM's KEK holds.
   - Do not use `DBUpdate1P2023.bin`. It is signed with the KEK 2023, which ESXi 7 VMs lack, and the firmware refuses
     it with "access denied".
   - Write the file unchanged as an authenticated append. That is `SetFirmwareEnvironmentVariableEx("db",
     "{d719b2cb-3d3a-4596-a3bc-dad00e67656f}", bytes, length, 0x67)`, with `SeSystemEnvironmentPrivilege` enabled
     right before the call. `Get-SecureBootUEFI` drops the privilege again.
   - `Set-SecureBootUEFI` with the file split into signature and content was refused. The Windows task
     `\Microsoft\Windows\PI\Secure-Boot-Update` with `AvailableUpdates = 0x40` ran, cleared the value and changed
     nothing while Secure Boot was off.
3. **Check** that `[Text.Encoding]::ASCII.GetString((Get-SecureBootUEFI db).bytes)` now contains "Windows UEFI CA 2023",
   then shut down.
4. **Secure Boot on, a new vTPM, and encryption** in one reconfigure: a `VirtualTPM` device, plus `CryptoSpecEncrypt`
   with the native key provider and an **empty** `keyId`. `GenerateKey` refuses a native key provider.
   - Encrypting the home writes a new `<name>_1.nvram`.
5. **Power on.** `vmware.log` shows `SECUREBOOT: Image APPROVED`, and Windows reaches the logon screen.

## Findings

- **What the downloaded files look like:**
  - An encrypted VM's `.nvram`, downloaded over the datastore HTTP interface (`/folder`), is ciphertext with the header
    `ENCOBJBE`.
  - The `.vmx` is plain text, except that it carries `encryption.keySafe` and `encryption.data` (the wrapped data key).
  - An unencrypted VM's `.nvram` downloads as is.
- **What a vSphere backup holds today:**
  - Kept: device list, firmware and the Secure Boot flag (`VSphereConfig`).
  - Not kept: the `.nvram`, the `.vmx` and the encryption.
  - `VSphereVmSpecBuilder` leaves the vTPM out.
  - Instant recovery warns about a vTPM and refuses encrypted disks.
- **XCP-ng:** backups use `export_metadata` and restores `import_metadata`; whether `VM.NVRAM` and vTPMs survive is to
  be checked (spike X1/X2). The restore warns "TPM contents are not part of the backup". Computers restored to XCP-ng
  only check that the pool has UEFI certificates at all.
- **Hyper-V:** restores define a fresh VM with a Secure Boot template; the guest state file (`.vmgs`, UEFI variables and
  vTPM) is not backed up.
- **A comparable product:**
  - It reads encrypted VMs decrypted through the vendor's licensed disk library, which we may not use.
  - It needs the key provider for vTPM VMs. In this vCenter's events its instant recovery registered the VM from the
    backed-up `.vmx`/`.nvram`, then encrypted the VM home with the key provider.
  - For restore points from before the 2023 Secure Boot update, its documented workaround is turning Secure Boot off.

## Decisions

- **Platforms:** one spec for all three, with vSphere first (user, 2026-12-14).
- **Encrypted VMs with a vTPM** come back with their original key material: the backed-up `.vmx` encryption lines plus
  the encrypted `.nvram`, registered again. Then TPM contents (BitLocker), db and boot entries return. If the key
  provider cannot serve the key, the VM gets a new empty vTPM and encryption by the original or default provider, with
  a warning (user, 2026-12-14).
- **No usable firmware state and a boot manager signed by the CA 2023:** the restore turns Secure Boot off and explains
  why and how to add the CA (user, 2026-12-14).
- **Firmware state is optional metadata in the restore point.** No new repository format; copy jobs, tape and S3 carry
  it.
- **Reads go over public interfaces only:** datastore HTTP, the vim25 API, the public XenAPI, and WMI or PowerShell on
  Hyper-V hosts. No VDDK and no NFC.

## Context

- **Visuals:** none.
- **References:** see `references.md`.
- **Product alignment:** restores must produce bootable VMs on every supported platform. The integration policy (public
  APIs only) rules out decrypting through vendor libraries.

## Standards Applied

- **console/help-and-hints:** the restore wizard's checks and the restore point details get new notes and warnings.
- **docs/manual-style:** new manual sections on Secure Boot, UEFI variables and vTPM, in English and German.
