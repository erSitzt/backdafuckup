# Computer Backup — Shaping Notes

## Scope

Back up **physical computers** with our agent, managed centrally by this server, and restore them:
- single files and folders;
- the whole computer as a **new VM** on XCP-ng or vSphere ("P2V");
- **instant recovery** of the computer as a VM on vSphere and on XCP-ng;
- **bare metal**, from recovery media built from the computer's own Windows RE.

Windows PCs in the office network and physical Windows servers (SQL Server, domain controllers, file servers) come first, then Linux, then macOS (file-level only). The behaviour of the agent products of commercial backup suites is the reference (Veeam Agent for Microsoft Windows, from its public user guide); nothing of theirs is used.

## Why

Today the server protects VMs and Kubernetes only; the guest agent is a helper of VM jobs and is found by its VM id. Physical machines (workstations with special hardware or software, servers without a hypervisor) need the same protection, in the same repositories, with the same restore paths, so that one product covers them.

## Decisions by the user (2026-11-22)

| Topic | Decision |
|---|---|
| Machines | Windows PCs in the office network and physical Windows servers first; then Linux; then macOS. Roaming laptops are out of scope for now. Tens of computers, not hundreds. |
| What is backed up | Per job: the whole computer (all fixed disks as images through VSS), or selected folders (file-level). |
| Restores | Files; as a new VM on XCP-ng or vSphere; instant recovery on vSphere **and XCP-ng** (instant recovery on XCP-ng is new and then serves XCP-ng VMs too); bare metal. |
| Incrementals | No kernel driver for changed block tracking now. The agent reads the allocated data of the VSS snapshot on every run, hashes and compresses it, and sends only the chunks the repository does not have ("hash first"). A CBT filter driver is a later optimisation. |
| Management | Central: jobs and schedules live on the server. The agent is installed by push (host name and a Windows credential) or with the existing setup package and token. A computer that was off at the scheduled time is backed up when it is online again, until the next scheduled run. |
| P2V boot | Fixed **offline at restore time**: the server patches the SYSTEM hive of the restored image (boot start of the generic storage drivers) through a write layer. The source computer is not changed; the agent only flushes the SYSTEM hive before the snapshot (`RegFlushKey`), so that the hive in the snapshot is clean. |
| Bare-metal media | Built from Windows' own Windows RE (`winre.wim`) plus our restore tool; the computer's drivers come from its restore point. No Windows ADK. |
| Order | On the roadmap next, before users, roles and audit. |
| Tests | A Windows 11 test VM treated as a computer (repeatable), then a real test PC (bare metal, drivers) and a physical server. |

## Out of scope (this spec)

- Roaming laptops outside the office network (no relay or gateway).
- A changed-block-tracking kernel driver (later optimisation).
- Local jobs configured on the computer itself.
- Dynamic disks, Storage Spaces, ReFS images in phase 1 (skipped with a warning).
- Conversion between BIOS and UEFI, and restores to smaller disks, at bare metal.

## Context

- **Visuals:** none.
- **References:** see `references.md`; the agent, VSS DLL, data mover, repository writer, file-level restore, restore sessions and instant recovery are reused.
- **Product alignment:** the mission names application-aware backup with our own agent and public APIs only; physical computers extend it. Roadmap: next item of phase 2.

## Standards applied

See `standards.md`: the conventions of the foundation spec, public interfaces only, never change what we did not create, errors name the place, and the additions for this spec (the source computer stays unchanged; hash-checked uploads; agent works on .NET 10 and .NET Framework 4.8).
