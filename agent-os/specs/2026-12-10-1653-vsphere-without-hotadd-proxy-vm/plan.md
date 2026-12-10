# Plan: vSphere without a HotAdd proxy VM — datastore HTTP reader and managed proxy VMs

## Context

Every vSphere disk read goes through HotAdd today. That needs a Linux proxy VM in the vCenter, which brings two problems:
- **No backup without a proxy VM.** An installation with only physical SAN proxies (the PR12 case) cannot back up vSphere VMs.
- **The VMFS array-snapshot reader has no anchor.** It needs an independent read path for a disk's first backup and for verify mode. Today that path is HotAdd, and nothing else.

A commercial product solves this with VDDK's network mode (NFC over TCP 902). Our integration policy rules that out, because VDDK is gated and NFC is undocumented.

User decisions (2026-12-10):
- Build **both** in one spec.
  - A **datastore HTTP reader**: the public `/folder` interface with Range requests. It needs no VM.
  - **Managed proxy VMs** that the server deploys in the vCenter itself.
- The lifecycle of a managed proxy is **selectable per vCenter connection**: kept and managed, or deployed and removed per run.
- Image: **Debian for both phases** (decided after looking at Canonical's IP policy: a redistributed modified Ubuntu needs Canonical's approval or removed marks and rebuilt binaries; Debian only forbids its name in product names). First the **official Debian cloud image**, downloaded and set up at the customer's site. An **own appliance on Debian is prepared** but not used yet. Alpine was considered: smaller, but musl and OpenRC would need a second agent build and init integration.

## Design

### A. Datastore HTTP reader (transport `datastore-http`)
- **What it reads:** the file frozen under the backup snapshot, which is `VSphereSnapshotDisk.FileName` (`VSphereBackupSession.cs:679-700`).
  - Its descriptor (VMDK text, a public format) gives the extent, the `-flat.vmdk`.
  - Range GETs read only the CBT extents. `FullAllocated` `"*"` already limits a first backup to the allocated areas (`VSphereBackupSession.cs:346-375`).
- **Refused for now, with the reason in the log:**
  - a frozen file that is a delta, i.e. the VM has snapshots of its own;
  - vSAN and vVols datastores;
  - encrypted disks;
  - RDM disks.

  These disks are read by HotAdd, through an existing proxy or a managed one.
- **Endpoint:** the ESXi host directly, at `https://<host>/folder/<path>?dcPath=<dc>&dsName=<ds>`.
  - The ticket comes from `SessionManager.AcquireGenericServiceTicket`, a public vim25 call.
  - The host pin comes from `HostSystem.config.certificate`. Reuse `VSphereProvider.CreateHostHandler` and `VSphereInventory.GetHostPinsAsync`, the precedent in `VSphereGuestOperations.UploadFileAsync`.
  - Fallback: vCenter's own `/folder` with the session cookie, which needs a new send on `VimTransport`.
  - The datacenter of the datastore comes from `VSphereRestoreSession.DatastoreAsync` (564-583), moved to a shared helper.
- **Reader:** `DatastoreHttpReader : IDiskReader` with N connections (job setting, default 4, at most 8) and bounded in-flight requests.
  - It backs off on 503/429, because ESXi throttles heavy clients.
  - It checks that the size matches the disk capacity.
- **Choice in `VSphereBackupSession.OpenReaderAsync`:** it evaluates `options.Transport`, which vSphere ignores today.
  - New `DiskTransportMode` values `HotAddOnly` and `DatastoreHttpOnly`.
  - `Automatic` means HotAdd when a usable proxy exists or can be deployed (C), otherwise datastore HTTP.
  - The job editor shows a transport choice for vSphere: Automatic, HotAdd, Network (datastore HTTP).
- **Release:** `ReleaseSnapshotAsync` → `CloseReadersAsync` must close datastore HTTP readers too. Removing the snapshot consolidates into the frozen file.
- **Data path:** a network transport. The name must not start with `hotadd` (`DataPathInterfaces.OverNetwork`). Endpoints are the host's management IP and the reader's card.
- **Read by the proxy itself (stage 4):** only if spike S1 shows that one ticket serves many Range requests.
  - New `DirectSourceKinds.DatastoreHttp` with URL, ticket and host pin, but never the session cookie.
  - Capability `datastore-http-v1`.
  - `ProxyDirectDiskBackup.OpenDatastoreHttpAsync` follows `OpenNbdAsync` (131-172).
  - On failure the proxy throws `DirectSourceUnavailableException`, and the server reads instead.
  - If tickets are single-use, the server reads.
- **Restore:** not over this path, because `/folder` PUT writes only whole disks of powered-off VMs. Restores use HotAdd, with managed proxies from C.

### B. Trust anchor of the VMFS reader without HotAdd
- **No change to the VMFS code.** Verify mode (`ArraySnapshotService.cs:221`) and the refused first backup (`BackupSessionRunner.cs:1379-1383`) both call `backup.OpenReaderAsync`. With A, that call picks datastore HTTP when no HotAdd proxy is there.
- **The anchor stays independent.** Datastore HTTP reads through the ESXi host's own file layer, not through our VMFS parser.
- **Texts change back.** Remove "needs a HotAdd proxy as well" from today's error text (`VSphereBackupSession.cs:511-514`) and from `storage-snapshots.md`. Instead, say which path read the first backup.

### C. Managed proxy VMs
- **Settings per vCenter connection** (new entity fields plus migration, API, and the connection's console page):
  - on/off;
  - lifecycle **Kept** or **Per run** (removed after the last job that needs it, plus a grace time);
  - placement per cluster: datastore, port group, folder, resource pool;
  - network: DHCP or a static pool (addresses, prefix, gateway, DNS);
  - size (vCPU and RAM);
  - name prefix.
- **Privilege check:** `AuthorizationManager.FetchUserPrivilegeOnEntities` checks VM create/delete/config, vApp import, datastore allocate space, network assign and resource pool assign. The settings test lists what is missing.
- **Image (`IProxyImageSource`):**
  - `DebianCloudImage`: the server downloads the raw image of the current stable release from cloud.debian.org (`generic`, or `genericcloud` if S2 shows its kernel has PVSCSI and VMXNET3) and checks it against the published checksums (and a signature, if Debian publishes one for cloud images; S2 finds out). An offline installation uploads the image instead.
  - `ApplianceImage`: see D.
- **Template, without ImportVApp:**
  - `CreateVM_Task` with a PVSCSI controller, VMXNET3 and `disk.EnableUUID=TRUE`.
  - The raw image goes up as a flat VMDK through a datastore HTTP PUT, with the descriptor from `VSphereVmdkDescriptor` (instant recovery). The disk is then extended to the configured size; cloud-init grows the file system.
  - The VM becomes a template `bdfu-proxy-template-<image version>` per cluster/datastore.
- **Deploy:**
  - Clone the template.
  - Set `extraConfig`: `disk.EnableUUID=TRUE`, plus `guestinfo.metadata` and `guestinfo.userdata` (base64) for cloud-init's VMware datasource. These carry the network config, the server URL and pin, and a one-time install token.
  - cloud-init runs the existing proxy install script (`docs/manual/proxies.md` 52-64), and the agent enrolls.
  - The proxy entity is marked "managed by connection X".
  - A ledger entry is written before the clone, so a crash leaves nothing behind. This follows the `VSphereArtifactKinds` ledger pattern.
  - The VM carries a tag or annotation as ours. Cleanup touches only those VMs.
- **Use:**
  - `VSphereHotAdd.ResolveAsync` and `HotAddSlots.Choose` see managed proxies like any other.
  - When no usable proxy can see the VM's datastores, the session asks the manager for one in that cluster and waits for it to enroll, with a timeout and a message.
  - The managed proxy sends to the repository holder directly (stage 5) or to the server.
  - Restores and quick rollback get one the same way.
- **Hardening:**
  - no password login;
  - SSH off unless the admin adds a key;
  - unattended-upgrades on;
  - the agent's self-update as for other proxies.
- **Removal:** a button per managed proxy and per connection. Per-run proxies are removed by reference count and grace time. The cleanup finds orphans by tag and ledger.

### D. Own appliance, prepared but not yet the default
- `deploy/appliance/` holds a build script with open-source tools only (no ovftool):
  - the Debian cloud image;
  - the agent and its settings preinstalled (virt-customize or a chroot);
  - the same raw-disk output the server uploads in C, plus an OVA (`qemu-img convert -O vmdk -o subformat=streamOptimized` and our own OVF writer) for admins who deploy it by hand.
- A CI job builds it as an artifact. It is not part of releases and is not selectable in the console yet, only through a setting.
- **Naming:** "Debian" is not used in the product name; texts say "based on Debian" with the note that we are not affiliated with the Debian project (Debian trademark policy).

## Tasks

### Task 1: Save spec documentation
Create `agent-os/specs/2026-12-10-1653-vsphere-without-hotadd-proxy-vm/` with:
- `plan.md` (this plan);
- `shape.md` (the decisions above, and the PR12 background);
- `standards.md`: `console/help-and-hints`, `docs/manual-style`, the integration policy;
- `references.md`:
  - `VSphereBackupSession.cs`, `VSphereHotAdd.cs`, `VSphereGuestOperations.cs`, `VimSession`/`VimTransport`;
  - `ArraySnapshotService.cs` and `ArrayDiskReaders.cs`;
  - `ProxyDirectDiskBackup.cs`, `RepositoryOnProxy.cs`;
  - `BackupSessionRunner.cs` 1356-1520;
  - `XenBackupSession.cs` 684-776 as the transport and fallback pattern;
  - the report `reports/VMware vSphere integration access.md`.

Add a roadmap entry "in progress". Commit.

### Task 2: P0 spikes in the lab
Only in the vCenter test folder and resource pool, and only after asking first.
- **S1, datastore HTTP on the running lab vSphere VM:**
  - Take a snapshot.
  - Read Range regions of the frozen flat file from the ESXi host with a generic service ticket. Compare them with the same regions read by HotAdd on the Linux test proxy.
  - Measure 1/4/8 connections.
  - Find out whether a ticket can be used more than once and how long it lives.
  - Try vCenter's `/folder` as the fallback.
  - Check that snapshot removal is not blocked while or after we read.
- **S2, Debian cloud image:**
  - Create the VM in the test folder, upload the raw image as a flat VMDK via datastore HTTP PUT, extend the disk.
  - Check `generic` against `genericcloud` (PVSCSI, VMXNET3), and whether Debian signs the cloud image checksums.
  - Clone with guestinfo cloud-init and DHCP in the VLAN the Linux test proxy uses.
  - Install the agent with a token and let it enroll.
  - Do one HotAdd backup with it.
  - Remove it again.
- Record the results in the spec. They decide whether the proxy can read datastore HTTP itself, in A.

### Task 3: P1, datastore HTTP reader on the server
- **vim25 additions:** `AcquireGenericServiceTicket` and a send for vCenter `/folder`.
- **Reader code:** the shared datacenter helper, the descriptor parser (flat extent only) and `DatastoreHttpReader`.
- **Session selection:** the transport choice in `OpenReaderAsync`, the refusals, closing the reader on release, the data path, telemetry and the job transport select for vSphere.
- **Tests:**
  - a fake ESXi `/folder` in `FakeVsphereLab` with Range, tickets and 503;
  - a full and a CBT incremental backup without any HotAdd proxy;
  - a delta disk refused to HotAdd;
  - vSAN refused;
  - a throttle retry.

### Task 4: P2, trust anchor without HotAdd
- A storage-snapshot job with only a SAN proxy:
  - the first backup comes over datastore HTTP;
  - verify mode compares against datastore HTTP;
  - the second backup is array-vmfs-direct.
- Add the missing VMFS verify-mismatch test (trip, then reset).
- Update the texts and the manual.

### Task 5: P3, the proxy reads datastore HTTP itself
Only if S1 allows it. `DirectSourceKinds.DatastoreHttp`, capability `datastore-http-v1`, the agent branch, fallback to the server; tests in `ProxyDirectDiskBackupTests` and `ApiIntegrationTests.DirectSources`.

### Task 6: P4, managed proxy VMs
- Settings, migration and API, the privilege check.
- The image store with download, signature check and upload; template import.
- Deploy, enroll and mark; ledger and cleanup; lifecycle Kept and Per run with reference count; on-demand use in backup, restore and rollback.
- Tests use a fake vCenter: CreateVM, datastore PUT, CloneVM and guestinfo in `FakeVsphereLab`, and a fake enrollment.

### Task 7: P5, own appliance prepared
`IProxyImageSource.ApplianceImage` (Debian based), the `deploy/appliance` build script, the OVF writer with a test, and a CI artifact job. Not part of releases.

### Task 8: P6, console and manual
- **Console:** vSphere connection page (managed proxies section with test and remove), job editor transport choice, proxies list shows "managed", field hints and page help.
- **Manual, EN and DE:** `vsphere.md`, `proxies.md`, `storage-snapshots.md`, glossary, and the permissions list for the vCenter role.

### Task 9: P7, lab and wrap-up
- New lab runbook rows: datastore HTTP full and incremental; delta refused; trust anchor with only a SAN proxy (the PR12 jobs, without the Linux test proxy); managed proxy Kept and Per run; restore through a managed proxy; crash cleanup.
- Full suite, scan, commit, push, CI, deploy when idle, memory, roadmap "done".

## Verification
- **Unit and integration tests** per phase, with the fake vCenter and ESXi `/folder`, the fake VMFS reader and fake enrollment.
- **Full suite** via `scripts/test.sh`; CI green on Linux, Windows and integration.
- **Live, in the vCenter test folder only:**
  - The PR12 vSphere job runs with only the production SAN proxy. Its first backup comes over datastore HTTP, and verify mode compares against it.
  - A managed proxy is deployed, backs up, restores and is removed again.
