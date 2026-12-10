# vSphere without a HotAdd Proxy VM — Shaping Notes

## Scope

Back up vSphere VMs without a HotAdd proxy VM, and give the VMFS array-snapshot reader an independent anchor that is not
HotAdd. Two parts: a reader over the public datastore HTTP interface (`/folder` with Range requests, no VM at all), and
proxy VMs that the server deploys, updates and removes in the vCenter itself.

## Background

- PR12 of the lab runbook (2026-12-10): a vSphere job from storage snapshots with only a physical SAN proxy failed on its
  first run. A disk's first backup and verify mode read the VM snapshot by HotAdd, by design: the VMFS reader is used
  from a disk's second backup on, so that every run is checked against the previous restore point. If the first backup
  came from the VMFS reader too, later checks would compare the reader with itself and a systematic error would never
  show.
- The user asked why commercial products back up vSphere VMs without storage access and without a proxy VM: they use
  VDDK's network mode (NFC over TCP 902). The integration policy rules out VDDK (gated, partner-only since 2026-08) and
  NFC (undocumented); see `reports/VMware vSphere integration access.md`.

## Decisions

- **Both parts in one spec** (user, 2026-12-10): the datastore HTTP reader, and managed proxy VMs.
- **Lifecycle of a managed proxy is selectable per vCenter connection** (user): kept and managed (deployed once,
  updated like other agents), or deployed and removed per run.
- **Debian for both phases** (user, after the trademark question):
  - Canonical's IP policy asks a redistributed modified Ubuntu to be approved by Canonical, or its marks removed and
    its binaries rebuilt. Downloading the unmodified image at the customer's site would be fine, but an own appliance
    on Ubuntu would not.
  - Debian's trademark policy only bars the name in product names; "based on Debian" with a disclaimer is allowed.
  - Alpine was considered (smaller), but musl and OpenRC would need a second agent build, a second init integration
    (installer, service, self-update, proxy preparation) and a second test matrix, for a size gain that does not matter
    on a VM with a disk of some GB.
- **First the official Debian cloud image** (user: "erstmal 1"), downloaded and checked at the customer's site; an
  **own appliance is prepared already** (user: "aber schonmal eigene appliance vorbereiten"), built in CI, not released
  and not the default yet.
- **No ImportVApp:** the template VM is created with `CreateVM_Task` and its disk uploaded by datastore HTTP PUT, the
  same interface the reader uses.
- **Spike S1 (2026-12-10):** the ESXi host does not serve the disk of a running VM over `/folder`, not even the base frozen
  under a snapshot (HTTP 500); powered-off VMs read at up to 111 MB/s with 8 connections; service tickets are single-use.
  **User decision after S1:** managed proxy VMs are the main path; datastore HTTP stays for the template upload and, as an
  optional last task, for powered-off VMs. The VMFS reader's anchor stays HotAdd, through a managed proxy when the job has
  no HotAdd proxy of its own.
- **Restores** are not done over datastore HTTP (whole-disk PUT only); they use HotAdd through a managed proxy.
- **Spikes first** in the vCenter test folder: whether `/folder` serves the frozen disk of a running VM, whether one
  service ticket serves many Range requests (that decides whether a proxy can read it itself), throughput, and the
  Debian image on VMware (drivers, cloud-init guestinfo, enrollment).

## Context

- **Visuals:** none.
- **References:** see `references.md`.
- **Product alignment:** roadmap "VMware vSphere support" (public APIs only, no VDDK) and "Storage snapshots for
  vSphere"; the integration policy in `agent-os/product/tech-stack.md`; the principle that proxies work out of the box
  (the agent makes its settings itself, nothing is run by hand on a proxy).

## Standards Applied

- console/help-and-hints — the vSphere connection page, the job editor's transport choice, the proxies list.
- docs/manual-style — `vsphere.md`, `proxies.md`, `storage-snapshots.md`, glossary, in English and German.
