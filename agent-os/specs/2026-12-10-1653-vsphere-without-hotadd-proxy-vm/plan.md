# Plan: vSphere without a HotAdd proxy VM — managed proxy VMs (datastore HTTP only where it works)

## Context

Every vSphere disk read goes through HotAdd today. That needs a Linux proxy VM in the vCenter, which brings two problems:
- **No backup without a proxy VM.** An installation with only physical SAN proxies (the PR12 case) cannot back up vSphere VMs.
- **The VMFS array-snapshot reader has no anchor.** It needs an independent read path for a disk's first backup and for verify mode. Today that path is HotAdd, and nothing else.

A commercial product solves this with VDDK's network mode (NFC over TCP 902). Our integration policy rules that out, because VDDK is gated and NFC is undocumented.

User decisions (2026-12-10; the last one after spike S1):
- Build **both** in one spec.
  - A **datastore HTTP reader**: the public `/folder` interface with Range requests. It needs no VM.
  - **Managed proxy VMs** that the server deploys in the vCenter itself.
- The lifecycle of a managed proxy is **selectable per vCenter connection**: kept and managed, or deployed and removed per run.
- Image: **Debian for both phases** (decided after looking at Canonical's IP policy: a redistributed modified Ubuntu needs Canonical's approval or removed marks and rebuilt binaries; Debian only forbids its name in product names). First the **official Debian cloud image**, downloaded and set up at the customer's site. An **own appliance on Debian is prepared** but not used yet. Alpine was considered: smaller, but musl and OpenRC would need a second agent build and init integration.

- **After S1: managed proxy VMs are the main path** (user, 2026-12-10). The ESXi host does not serve the disk of a running VM over `/folder`, not even the base frozen under a snapshot, so a backup of running VMs without any VM is not possible on public interfaces. Datastore HTTP stays for the template upload and, later, for powered-off VMs.

## Design

### A. Datastore HTTP (`/folder`): what spike S1 found
- **Running VMs: no.** The host answers HTTP 500 for the flat file of a running VM, with or without a snapshot: it sends the
  `Content-Range` header, then fails, with an empty body. The running VM holds the frozen base open; vCenter's own
  `/folder` fails the same way. Small files of the same VM (descriptor, `vmware.log`) read fine.
- **Powered-off VMs: yes.** 206 with Range and the GPT header where it belongs. One connection 36 MB/s, 4 connections
  95 MB/s, 8 connections 111 MB/s (8 MiB requests; the test client's 1 GbE link was the limit).
- **Tickets are single-use.** `AcquireGenericServiceTicket` (fields in the order `method`, `url`) gives a ticket for one
  request; a second request with it gets 401, and the host sets no session cookie. A new ticket costs about 28 ms against
  vCenter, and a kept-alive connection takes the next request with a new ticket. On the host, `dcPath` is
  `ha-datacenter`; the ticket's `sslThumbprint` (SHA-1) pins the host.
- **Consequences:** no transport for running VMs over `/folder`, and no reading of `/folder` by a proxy (stage 4). What
  stays: the template upload in C (a PUT of a new, unlocked disk, a ticket with `httpPut`), and, as the last and optional
  task, a `datastore-http` reader for powered-off VMs on the server (a ticket per request, Range reads of CBT extents).

### B. Trust anchor of the VMFS reader: HotAdd through a managed proxy
- **No change to the VMFS code.** Verify mode (`ArraySnapshotService.cs:221`) and the refused first backup
  (`BackupSessionRunner.cs:1379-1383`) call `backup.OpenReaderAsync`, which reads by HotAdd.
- **A storage-snapshot job without a HotAdd proxy** gets a managed proxy for the disk's first backup and for verify mode,
  when managed proxies are on for its vCenter connection. The later runs read through the SAN proxy as before.
- **Texts:** the error text (`VSphereBackupSession.cs:511-514`) and `storage-snapshots.md` name both ways: add a HotAdd
  proxy to the job, or turn on managed proxies for the vCenter connection.

### C. Managed proxy VMs
- **Settings per vCenter connection** (new entity fields plus migration, API, and the connection's console page):
  - on/off;
  - lifecycle **Kept** or **Per run** (removed after the last job that needs it, plus a grace time);
  - placement per cluster: datastore, port group, folder, resource pool;
  - network: DHCP or a static pool (addresses, prefix, gateway, DNS);
  - size (vCPU and RAM);
  - name prefix.
- **Privilege check:** `AuthorizationManager.HasPrivilegeOnEntities` with the session's key checks, per object of the placement, the VM folder (create, clone, delete, configure, CD media, power, mark as template), the resource pool (assign VM), the datastore (allocate space, browse, file management) and the port group (assign network). The settings test lists what is missing.
- **Image (`IProxyImageSource`):**
  - `DebianCloudImage`: the `genericcloud` image (its cloud kernel has PVSCSI and VMXNET3). Debian publishes only
    `SHA512SUMS` over HTTPS for cloud images, no signature, and keeps dated builds for more than a year. So each product
    release names one dated build and its SHA-512; the server downloads that `tar.xz` (about 230 MB), checks the SHA-512
    and unpacks `disk.raw`. An offline installation uploads the same file instead.
  - `ApplianceImage`: see D.
- **Template, without ImportVApp:**
  - `CreateVM_Task` with a PVSCSI controller, VMXNET3, `disk.EnableUUID=TRUE` and a guest ID the host supports
    (`debian11_64Guest` on ESXi 7.0, from `EnvironmentBrowser.QueryConfigOption`). The template is never powered on.
  - The raw image goes up as a flat VMDK through a datastore HTTP PUT to the host (a ticket with `httpPut` per file), with
    the descriptor from `VSphereVmdkDescriptor` (instant recovery), and is attached with `ReconfigVM_Task`. A PUT writes the
    whole 3 GiB, zeros too (S2: 220 s from the test client), so it happens once per image version and datastore.
  - Clones are thin; the clone's disk is extended to the configured size, and cloud-init grows the file system.
  - The VM becomes a template `bdfu-proxy-template-<image version>` per cluster/datastore.
- **Deploy:**
  - Clone the template.
  - The cloud image has no open-vm-tools, so cloud-init cannot read `guestinfo`. The seed goes in as a NoCloud ISO
    instead: an ISO 9660 image with Joliet names and the label `CIDATA` (`user-data`, `meta-data`, `network-config`),
    written by our own small writer, uploaded next to the template and attached as the clone's CD-ROM. It carries the
    network config, NTP servers, the install command with its one-time token, and no password. After enrollment the
    CD-ROM is disconnected and the ISO deleted.
  - cloud-init runs the existing proxy install script (`docs/manual/proxies.md` 52-64), and the agent enrolls.
  - The proxy entity is marked "managed by connection X".
  - The proxy record (state `deploying`) is written before the clone and serves as the ledger: a crash leaves a record
    the cleanup finishes after 30 minutes.
  - The VM carries an annotation starting with `backdafuckup ` and `extraConfig` `backdafuckup.managedProxy=<proxy id>`;
    a template carries `backdafuckup.managedProxyTemplate=<image version>`, which the clone clears. Cleanup touches only
    VMs with these marks. The seed's file name is fixed per proxy (`bdfu-seed-<id>.iso`), so a seed left before its
    clone is found without browsing the datastore.
- **Use:**
  - `VSphereHotAdd.ResolveAsync` and `HotAddSlots.Choose` see managed proxies like any other.
  - When no usable proxy can see the VM's datastores, the session asks the manager for one in that cluster and waits for it to enroll, with a timeout and a message.
  - The managed proxy sends to the repository holder directly (stage 5) or to the server.
  - A storage-snapshot job's first backup and verify mode get one the same way (B).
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
- **S1, datastore HTTP on the running lab vSphere VM** (done 2026-12-10; results in A: running VMs are refused, so the
  reader and the HotAdd comparison were dropped):
  - Take a snapshot.
  - Read Range regions of the frozen flat file from the ESXi host with a generic service ticket. Compare them with the same regions read by HotAdd on the Linux test proxy.
  - Measure 1/4/8 connections.
  - Find out whether a ticket can be used more than once and how long it lives.
  - Try vCenter's `/folder` as the fallback.
  - Check that snapshot removal is not blocked while or after we read.
- **S2, Debian cloud image** (done 2026-12-10, passed):
  - Debian 13 `genericcloud` build 20261209-2687, SHA-512 checked. Template VM created, descriptor, flat disk and seed ISO
    uploaded by PUT (201 each; the 3 GiB flat in 220 s, 14.7 MB/s in one stream), template marked, thin clone in 2.6 s,
    disk extended to 8 GiB.
  - Boot 12.5 s; cloud-init found the NoCloud seed on `/dev/sr0` (7 s), grew the root file system to 7.7 GB and ran the
    install command; the agent was online less than 30 s after power-on, with `hotadd-v1`.
  - A job with only this proxy backed up the running lab VM by HotAdd: 10 GB full in 31 s, read at 279 MB/s.
  - Open ports: SSH (keys only) and the local resolver. The clock was right from the host, but not synchronized by NTP
    (no NTP server reachable), so the seed sets the NTP servers.
  - Removed: the point, the job, the proxy entry, both VMs (`Destroy_Task`) and the directory with the ISO
    (`DeleteDatastoreFile_Task`).
- Record the results in the spec.

### Task 3: P1, managed proxy VMs (done 2026-12-10)

Built as planned, with these differences:
- The tar of the cloud image holds `disk.raw` as an old GNU sparse entry, which `System.Formats.Tar` does not read: an own
  small reader (old GNU sparse maps with extension blocks, base-256 numbers, checksums) over SharpCompress's xz stream.
  It reads the real image bit for bit as GNU tar unpacks it (an opt-in test, `BDFU_DEBIAN_IMAGE` and `BDFU_DEBIAN_DISK`).
- The seed ISO comes from an own writer, ported from the S2 spike: the ISO library pads the Joliet label with single
  bytes, which blkid reads as `CIDATA††††…`, so cloud-init would not find the seed. The library only reads the seed back
  in the tests.
- Restores and quick rollback lease a managed proxy in `VSphereRestoreSession.ProxyAsync`, backups in
  `VSphereBackupSession` when the job's proxies cannot read the disks or there is none.
- Settings also carry the disk size, NTP servers and SSH keys (one line `ssh-…`/`ecdsa-…` each).

- Settings per vCenter connection, migration and API, the privilege check.
- vim25 additions: `AcquireGenericServiceTicket` (`httpPut`), `CreateVM_Task`, `CloneVM_Task` with `extraConfig`,
  `ReconfigVM_Task` (disk extend), `MarkAsTemplate`, `Destroy_Task` for our own marked VMs only.
- The image store: Debian cloud image download with checksum (and signature, per S2) check, or upload; the template
  upload by datastore HTTP PUT with the host pin.
- Deploy, enroll and mark; ledger and cleanup; lifecycle Kept and Per run with reference count and grace time.
- On-demand use: `VSphereHotAdd.ResolveAsync` asks for a managed proxy when no usable one sees the VM's datastores, in
  backup, restore and quick rollback.
- Tests with a fake vCenter: CreateVM, datastore PUT, CloneVM and the seed CD in `FakeVsphereLab`, and a fake enrollment.

### Task 4: P2, trust anchor through a managed proxy (done 2026-12-10)
- A storage-snapshot job with only a SAN proxy and managed proxies on: the first backup comes by HotAdd through a
  managed proxy, verify mode compares against it, the second backup is array-vmfs-direct.
- Without managed proxies: the message names both ways.
- Add the missing VMFS verify-mismatch test (trip, then reset). Update the texts and the manual.

### Task 5: P3, own appliance prepared (done 2026-12-10)
`IProxyImageSource.ApplianceImage` (Debian based), the `deploy/appliance` build script, the OVF writer with a test, and a
CI artifact job. Not part of releases.

Built so:
- **Image source:** the setting `ManagedProxies:Image` (Version, FileName, Sha512, optional Url, DiskFile) replaces the
  pinned release; no interface was needed, as the appliance has the form of the Debian image (GNU sparse tar, xz).
  Settings that cannot work stop the server's start, naming the setting. Without a Url the console asks for the file
  and offers no download.
- **No agent in the image** (unlike the plan): the install command always downloads the server's own agent, so a
  preinstalled one would only be replaced. The appliance adds open-vm-tools and a first-start service that runs the
  install command from the OVF property `bdfu.installCommand` (hand deployment from the OVA) and turns SSH off.
- **Build:** `build.sh` (download, SHA-512, tar) and `customize.sh` (root: offset loop device, chroot, apt, fstrim).
  Tried in a privileged Debian container on the pinned image: 757 MB allocated, a 202 MB `.tar.xz` with 32 xz blocks
  that the server's reader reads bit-identical to the disk (the opt-in test with BDFU_DEBIAN_IMAGE/BDFU_DEBIAN_DISK);
  the OVA (qemu-img streamOptimized, 8 GiB) has 290 MB.
- **OVA:** `VSphereOvf` in Backdafuckup.VSphere writes descriptor, SHA-256 manifest and disk as ustar; `ova.cs` is a
  file-based .NET app with `#:project`. Not deployed in a vCenter yet.
- **CI:** workflow `appliance` (by hand, and on main when the folder changes) uploads the files as an artifact.

### Task 6: P4, console and manual (done 2026-12-10, before Task 5)

Built as planned. The image download from the console runs in the background with its progress in the image state (a
request would time out first); an installation without internet access copies the file into the folder the panel
names. Host inventory items carry their cluster's id for the cluster choice.

- **Console:** vSphere connection page (managed proxies section with test and remove), proxies list shows "managed",
  field hints and page help.
- **Manual, EN and DE:** `vsphere.md`, `proxies.md`, `storage-snapshots.md`, glossary, and the permissions list for the
  vCenter role.

### Task 7: P5, lab and wrap-up (done 2026-12-11)

Runbook section X, run on the production-like instance in the vCenter test folder (results in the runbook):
- **Passed:** X1–X8, and X9 in part. Kept and Per run both work; backup, restore as a new VM and quick rollback all
  ran through the same proxy VM. A static address works (X6); a storage-snapshot job whose only proxy is the SAN proxy
  takes a managed proxy VM for its first backup and verify mode (X8, the PR12 case).
- **Found and fixed in `d8090d2`:**
  - Debian's udev locks the CD-ROM door while the seed is in. Taking the CD out then waits on a vCenter question until
    vCenter gives up, and the deployment failed. The server now answers the question with Yes. A CD that still stays
    in only gives a warning, as the token on it is used up.
  - Templates of a datastore no placement lists, and all templates while managed proxy VMs are off, are now removed
    by the hourly cleanup.
  - The panel reads the inventory again when its hosts carry no cluster yet (read before this version).
- **Found and fixed in `cc865e8`:** the reasons why no proxy could read named the managed proxy VM itself as left out of
  automatic selection.
- **Found and fixed in `e4cb70a` and `b60672e`** (code review and X7):
  - A template whose making stopped half-way (a server restart during the upload) was never removed. The cleanup now
    removes it at start and hourly, together with its folder, which kept the uploaded disk.
  - A VM backup cut short by a shutdown logged "Stopped by user" and was counted as succeeded.
- **Not run:** removing the vCenter while a proxy VM exists (X9). A second connection to the same vCenter is refused as
  a duplicate, and the real one is refused first because jobs use it. The integration tests cover the refusal.

### Task 8: P6, optional: datastore HTTP reader for powered-off VMs
Only after the rest, if still wanted: `DatastoreHttpReader` on the server (ticket per request, Range reads of CBT
extents, descriptor parser for the flat extent, refusal of running VMs, deltas, vSAN/vVols, encrypted and RDM disks),
transport `datastore-http`, a fake ESXi `/folder` in `FakeVsphereLab`, and a lab row.

## Verification
- **Unit and integration tests** per phase, with the fake vCenter (CreateVM, CloneVM, datastore PUT), the fake VMFS reader
  and fake enrollment.
- **Full suite** via `scripts/test.sh`; CI green on Linux, Windows and integration.
- **Live, in the vCenter test folder only:**
  - A managed proxy is deployed, backs up, restores and is removed again; Kept and Per run.
  - The PR12 vSphere job runs with only the production SAN proxy and managed proxies on: its first backup comes through
    a managed proxy, and verify mode compares against it.
