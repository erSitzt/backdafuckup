# Product Roadmap

## Phase 1: MVP

- **Web UI:** easy-to-use web console on par with the established commercial suites, so admins can switch easily. It covers the dashboard, backup job setup, browsing restore points, guided restore wizards, and job status/history. Backups & Restore stays usable with hundreds of VMs: one row per VM grouped by job, filters in the address, VMs that missed a scheduled run or have no restore point marked
  - Settings per VM in the job (user request 2026-12-02; spec `2026-12-02-1238-per-vm-job-settings`, done 2026-12-03): a VM can deviate from its job in guest processing (off, failure policy, mode, credentials, copy-only) and SQL Server log backup (on/off, interval, databases left out); disks can be left out per VM (an exclusion list, or only the system disk; a restore can create them empty or leave them out); the VMs start in the order of the list. Pre-freeze/post-thaw scripts and guest file exclusions follow in their own spec
- **VM backup (XCP-ng / XenServer):** VM snapshot via XAPI, disks read over NBD into our own chunk repository (compressed, deduplicated). Full backups plus **CBT-based incrementals** (forever-incremental: every restore point is complete on its own). Built on a hypervisor-agnostic core so other platforms can be added later
  - Snapshot with memory, per VM in the job (spec `2026-11-10-1654-snapshot-with-memory`): `VM.checkpoint` pauses the VM, writes its RAM to a memory image and captures all its disks at one moment, so they match without VSS. The memory image goes into the restore point; a restore boots the VM cold, or resumes it where it was (only in the pool it was backed up in, a copy without network connections, never a domain controller). The pause is the price: about 2 minutes for 8 GiB RAM on shared storage in the lab, and VSS cannot hold writes that long, so such VMs get no guest processing
- **Backup from storage snapshots (XCP-ng + HPE Alletra Storage MP B10000):** keeps the live cluster almost unstressed during backup:
  1. A short VM snapshot, held only seconds, gives application consistency
  2. An array snapshot is taken, and the VM snapshot is removed immediately
  3. The backup proxy reads from the array snapshot over the SAN
  4. Changed blocks come from XAPI CBT

  Arrays connect through a storage plugin interface. In progress with spec `2026-11-18-1713-storage-snapshot-backup` (2026-11-18), for XCP-ng and vSphere, opt-in with verification.
  Storage systems have a type (user request 2026-11-30): each array provider describes its type (name, management API and port, account, the storage it serves), the console has it chosen when adding a system and shows it; HPE Alletra Storage MP B10000 is the only one so far, more are planned.
- **Backup targets:** a directory on a local volume first (e.g. an iSCSI LUN from the HPE MSA mounted on the backup server); then SMB and NFS shares and S3-compatible object storage
- **Scheduling & retention:** scheduled backup jobs with retention and rotation policies
- **Restore:** restore a VM to its original or an alternate host / SR
- **Status & alerting:** job logs, success/failure reporting and notifications
  - Prometheus metrics at `/metrics`, read with a metrics-only API token (spec `2026-11-10-1151-prometheus-metrics`). They cover:
    - VM snapshots (duration, wait, disk-to-disk gap, guest hold);
    - disks by transport, fallbacks and NBD connects;
    - sessions, and per VM the last backup, stale and no restore point;
    - pool storage (space, disks by kind, leftover snapshots);
    - repositories, agents, SQL log backups.
    
    Alert rules and a Grafana dashboard are in `deploy/monitoring/`. Mail and webhook notifications are still to come.
- **Application awareness:** application-consistent backups of Windows guests (VSS). Needs our own in-guest agent (VSS requester), because XAPI's quiesced snapshots were removed in XenServer / XCP-ng 8.1
  - On storage where the XAPI snapshot takes longer than VSS's 10 s (shared LVM, several disks): T-SQL snapshot backup for SQL Server 2022+, then an in-guest shadow copy that is reverted when the backup is read (spec `2026-11-04-2026-consistent-snapshots-slow-storage`)
- **Active Directory objects:** application-aware AD backup with object-level restore (spec `2026-11-06-2308-ad-object-restore`)
  - Backup: domain controllers are recognised and get a VSS full backup (AD records it); the directory's facts and consistency go into the restore point; a VM restore of a DC gets a new VM generation id (non-authoritative restore by Windows)
  - Explore: the restore point's `ntds.dit` is copied to a live DC of the domain and served there by Windows' AD Database Mounting Tool (dsamain); browse, search and compare every object with the live directory (unchanged, changed, deleted, recycled, gone); the copy is always deleted (close, idle time, restarts)
  - Restore over LDAP from a preview with typed confirmation: deleted objects reanimated with and without the Recycle Bin (tombstone attributes and memberships written back), gone ones re-created with a new SID, changed attributes and moves put back, new passwords set or accounts left disabled; nothing live deleted
  - Group policies: files in SYSVOL swapped in with their permissions, container, DACL, versions raised for clients and DFS-R, links added back
- **MS SQL Server:** application-aware backup and restore of SQL Server databases (spec `2026-11-03-0026-sql-server-restore`)
  - Backup: VSS, or the T-SQL snapshot backup for SQL Server 2022+ as a full (default) or copy-only backup, with the `.bkm` and LSNs in the restore point
  - SQL browser with export of the files (ZIP) and as `.bak`, publish without copying (loopback iSCSI with a write overlay), restore as a new database (same or another VM or instance), overwrite of the original with rollback
  - Recovery from agent crashes, VM reboots and server restarts
  - Log backups and point-in-time restore (spec `2026-11-05-1932-sql-log-backup-pitr`, moved up from phase 2 on 2026-11-05): log backups every 5/15/30/60 minutes or longer, run by the server through the agent and stored in the repository; native fulls (SQL Server before 2022, VSS mode, or on schedule) and daily system database fulls; a log-chain watch (other tools' backups, SIMPLE switches, forks, RPO) with a full at once on a break; one session per job and day; a SQL Server page per database with a timeline and a slider to the second; restore as a new database, overwrite with a last log backup, and publish at a point in time; `.bak` download of the fulls
- **File-level restore:** restore single files and folders from guest disks without restoring the whole VM. It moved here from phase 2 as a knock-out criterion (2026-11-02).
  - Browser download, back into the VM (Windows through the guest agent, Linux over SSH/SFTP with sudo), or to an SMB share.
  - File systems: NTFS, ext2/3/4, XFS, LVM (linear).
- **Kubernetes workloads** (spec `2026-11-11-1343-kubernetes-workload-backup`, user request 2026-11-11): the RKE2 agent nodes leave the VM backup (VM snapshots of the nodes disturbed their vSphere CSI volumes), so namespaces are backed up at the Kubernetes level:
  - their objects, and the data of PVCs on a CSI driver with snapshots (a short-lived VolumeSnapshot, copied at block level by a mover pod into the repository), with Velero-compatible hooks;
  - restore of a namespace (all or selected objects), a single PVC and files in the same cluster;
  - the server talks to the cluster API directly, or through an in-cluster agent that dials out.

  Built and checked on the test cluster on 2026-11-11 and 2026-11-12 (lab runbook K1–K11): connection, mover image, backup with hooks, restore of a namespace, apps and PVCs (also replacing a PVC in place), picked objects through the object explorer, files back into a live PVC (refused in namespaces with Pod Security `restricted`), and a mover pod deleted while it copies, over the direct API path and through the in-cluster agent (a tunnel for clusters the server cannot reach; the server keeps the agent's image at its own version). Jobs choose namespaces by name or by labels; `bdfu_k8s_*` metrics and two alerts cover snapshots, mover pods, hooks and agents.

  Phase 2, built and checked 2026-11-12 (lab runbook K12–K14): restore into another cluster (StorageClass mapping; a files data path for clusters without CSI snapshots, e.g. NFS) and whole-cluster DR (a cluster job with an exclude list, cluster-scoped objects, a cluster restore).

  Built 2026-11-12 to 2026-11-16 (lab runbook K15–K22):
  - **Platform profiles** (spec `2026-11-12-1952-kubernetes-platform-profiles`): what a platform makes itself (namespaces, CRD groups, objects, fields) as data, detected per cluster, instead of Rancher/RKE2 rules in code; tested on RKE2 and kind, other platforms from their public docs.
  - **File-level backup of volumes without snapshots** (spec `2026-11-12-1952-kubernetes-file-level-volumes`): NFS, hostPath and local PVs through a read-only shadow PV, incremental by file; opt-in pod volumes without a PVC and CSI volumes without snapshots (mounted by a pod) through an optional node agent; usage numbers from the node agent or Prometheus to warn about data that is not backed up; restores as files.
  - Open in the lab: local-path on kind (K18).

  Later: changed block tracking (CSI SnapshotMetadata) and group snapshots; then Kubernetes clusters on XCP-ng, whose PVs could be read through XAPI with CBT.

## Phase 2: Post-Launch

- **Proxy data movers and repositories on proxies (user request 2026-11-24; spec `2026-11-24-1246-proxy-data-movers`), next, before SMB/NFS/S3 targets:** physical or virtual proxies that reach the sources and storage for backups read, deduplicate, compress and write the backup themselves, so the data does not pass the backup server
  - One proxy kind with capabilities; per job automatic (direct, then proxy to proxy, then through the server) or a fixed list of proxies
  - Repositories on proxy-attached LUNs (iSCSI or FC), set up by the agent from the console (ReFS or XFS); stage 1 backup, restore, verify, GC; later instant recovery, file/SQL/AD restores and tape on the proxy, scale-out over several proxies
- **Computer backup (user request 2026-11-22; spec `2026-11-22-1608-computer-backup`), next before users/roles/audit:** physical Windows workstations and servers backed up by our agent, managed centrally (push install or setup package, schedules on the server, catch-up for computers that were off)
  - Whole computer (all fixed disks as images through a VSS snapshot; each run reads the allocated data, hashes it on the computer and sends only chunks the repository lacks) or selected folders
  - Restores: files; as a new VM on XCP-ng, vSphere or Hyper-V with an offline boot fix of the restored image; instant recovery on vSphere and on XCP-ng (new, then also for XCP-ng VMs); bare metal from media built from Windows RE
  - Agents send directly to the proxy that holds the repository (user request 2026-12-03; spec `2026-12-03-1937-agent-direct-to-proxy`, done 2026-12-07 in the lab; a real PC, runbook P24, follows): over the proxy's data port, disk images and folder backups; through the server only when the proxy is out of reach
  - Folder backups find every change their snapshot holds (user request 2026-12-04; spec `2026-12-04-1144-folder-change-detection`, done 2026-12-07): a stamp of each file's MFT record next to size and times (registry hives change without new times), an always-read list (loaded hives, masks per job), a full read every N days, visible fallbacks; changed files per restore point and companion files on restore
  - Catch-up after failures, a job setting (user request 2026-12-03, done 2026-12-07): the catch-up backs up computers that were off; optionally also those whose backup failed otherwise (off by default, the run's retries cover passing errors); a try stopped by a user is not caught up
  - Known folders and OneDrive in folder backups (user request 2026-12-08; spec `2026-12-08-1222-known-folders-and-onedrive`, done 2026-12-08, live check P28 passed; P29 on a real PC with OneDrive open): Desktop, Documents, Pictures, Downloads, Music, Videos and Favorites of every profile as checkboxes, found wherever they are redirected; files only online in OneDrive left out and counted, never downloaded; numbers in the server's texts in its regional format
  - GitHub releases with a Windows setup (user request 2026-12-08; spec `2026-12-08-1342-github-releases`; P1 update check done 2026-12-08; P2 setup and workflow built, P3 lab test passed 2026-12-08 (runbook U), dry runs on GitHub green 2026-12-08 (signed, runbook U9); first release v0.3.0 published 2026-12-08 (runbook U10)): on a tag on main a signed setup (installs PostgreSQL 17 when missing), the server ZIP, tape-recover and checksums as a GitHub release; the console shows when a newer release exists (no self-update)
  - Later: Linux (LVM snapshot or blksnap), then macOS (file-level from an APFS snapshot); a changed-block-tracking driver for Windows
- **Users, roles and audit (user request 2026-11-06):** more than one administrator; roles (e.g. administrator, operator who runs jobs and restores, read-only) checked on every endpoint, also for API tokens (a token acts with its user's roles; scopes per token later); an audit log of who did what (sign-ins, changes to jobs, credentials and repositories, restores, publishes, downloads, token use), kept in the catalog and shown in the console. API tokens (2026-11-06) are the first step: they already act as their user and mark each request as a token request.
- **Scoped roles and the SQL publisher (user request 2026-11-23):** developers publish SQL Server databases from restore points onto test instances themselves, never overwriting anything on production servers; roles that hold on object groups (VMs, computers, SQL instances by hand or by rules such as tags, folders, name patterns). Spec `agent-os/specs/2026-11-23-1344-scoped-roles-sql-publisher`.
- **Active Directory, follow-ups:** WMI filters and site links of group policies; security descriptors of objects; AD-integrated DNS zones and the configuration partition; authoritative restore through the product (`ntdsutil` in DSRM on an isolated copy); passwords from the backup (would need the backup's boot key; not planned unless asked); compare and restore across domains
- **Tape out (user request 2026-11-16; specs `2026-11-16-1804-tape-device-layer` and `2026-11-16-1804-backup-to-tape`):** copy backups to tape on an HPE MSL tape library (production: MSL6480, LTO-9), tested on a virtual tape library first
  - Device layer: SCSI commands from the public T10 standards, Windows pass-through and Linux SG_IO on the server, and a Linux tape agent for libraries on other hosts; libraries and standalone drives; WORM; LTO hardware encryption
  - Tape jobs: media pools and media sets with deduplication inside a set, our own documented format with a label and a catalog on every tape, software encryption by passphrase, SQL log backups along with their restore points
  - Restore: back into a repository, or a VM directly through a temporary cache; a recovery command that works without the server
- **Scale-out repositories (user request 2026-11-17; spec `2026-11-17-1250-scale-out-repositories`):** several directory repositories on different volumes (extents) form one repository that jobs target
  - Placement: each chain (one job's restore points of a VM or namespace, with its SQL Server backups) lives on one extent; new chains go where there is most room; a chain whose extent is sealed, in maintenance or offline starts a new full elsewhere
  - Operations: move chains between extents (same ids, only missing chunks copied), seal, maintenance, evacuate, add and remove extents, convert an existing repository by adding an extent
  - Balancing: by hand with a preview, or automatically in a time window when an extent runs low or the extents are too unequal
- **Repository detail page (done 2026-12-15, user request; spec `2026-12-15-1848-repository-detail-page`):**
  a page per repository of every kind with an overview (space, restore points, stored size, data reduction, last
  maintenance, settings) and its content per backup job, copy job and "Without job", down to the objects; an
  administrator deletes whole backups there (a job's, an object's or those without a job) in one maintenance session
  with a preview and one garbage collection
  - Done before (96ac801): the repository list links its restore point count to the Backups page filtered to it
  - Code done 2026-12-15: the contents API and the deletion through maintenance sessions (6395ef3), the page for
    every repository with tiles, facts and contents, the Contents tab of scale-out repositories, the manual (en and de)
  - Checked live 2026-12-15: the contents of every repository match the catalog; a throwaway job's two restore
    points deleted in one maintenance session; their 2.6 GB freed once they were older than the garbage collection's
    10-minute safety window
  - Added 2026-12-15 on the user's choice: deleting the backups without a job (or of a removed copy job) takes their
    SQL Server backups too, which no retention removes any more; a job's own follow its SQL retention
  - Fixed 2026-12-16/17: the start marks the backups before it queues their session (28f72be); a stopped or failed
    deletion makes what it did not get to available again, and waiting sessions start and stop atomically (70a10ad)
- **A job's name opens its last run (done 2026-12-17, user request):** in the job list, a backup or copy job's name
  opens its newest session; the session page steps to the job's run before and after it and leads to the job's
  settings; a job that has not run yet opens its settings
- **A job's actions as buttons (done 2026-12-17, user request):** the job list shows run, active full, edit, pause and
  delete as buttons in the row instead of a menu; those the role does not allow are greyed out and say which role
- **Maintenance of S3 repositories without the right to list uploads (fixed 2026-12-17, user report):** the
  maintenance of an S3 repository at an internet provider failed every day after its work was done, because the key may
  not list multipart uploads (403); the garbage collection now notes that in the session log and finishes (a lifecycle
  rule of the bucket aborts such uploads); another failure there is a warning
- **Tape files whose trailer fills a block exactly (fixed 2026-12-17, found while documenting the formats):** the writer
  then ends the file with an empty last block, which the reader took for data after the trailer, so such a restore
  point, SQL backup, label or catalog file could not be read; the reader now accepts it (also on tapes written before)
- **Offsite / immutable copy (user decisions 2026-11-26), in three steps:**
  - **Backup copy jobs and GFS retention (spec `2026-11-26-1108-backup-copy-jobs`, done 2026-11-26):** copy the restore points and SQL Server backups of selected backup jobs into another repository (server, proxy, scale-out; in-house or a proxy at another site), immediately or on a schedule, with a bandwidth limit, a time window and cheap resume; own retention with weekly/monthly/yearly points, GFS for backup jobs too; data path automatic (on one proxy, proxy to proxy, through the server)
  - **S3 repositories (spec `2026-11-27-0924-s3-repositories`, done 2026-11-27):** a second fire compartment at an internet provider; held by the server or a proxy; copy jobs work against them unchanged; tested against RustFS and SILO, and on 2026-12-07 at an internet provider (a copy job from a proxy, 397 GB in 5 hours)
  - **Encryption at rest and S3 Object Lock (user request 2026-12-09; spec `2026-12-09-2316-repository-encryption-object-lock`, done 2026-12-10; lab S25 against a second S3 service passed 2026-12-13, S19 after the lock days 2026-12-20):** every repository kind encrypted when it is created, with keys from the shared key list (passphrase or key file, like tape); the provider or a thief sees only sizes and counts; S3 repositories immutable for a period in days through Object Lock (Compliance or Governance), with detection of and recovery from deletes; hardened local repositories later
- **In-app manual and context help (user request 2026-11-29; spec `2026-11-29-1617-in-app-help`, done 2026-11-29):** the user manual in the console under Help, one source in `docs/manual/` (the admin guide is absorbed), written for administrators, backup operators, restore operators and SQL publishers; a help drawer per page with tips for the reader's role, uniform field hints and glossary terms, a getting-started card and empty states, a guided tour; English first, German later
- **German manual (user request 2026-12-07; spec `2026-12-07-1322-german-manual`, done 2026-12-07):** the manual, page help, glossary and tour in German (IT German, "Sie"), chosen per user under Your Account; translated headings keep their English ids; a test keeps each German file in step with its English one. The console stays English for now.
- **Product screenshots (user request 2026-11-30; spec `2026-11-30-0946-product-screenshots`, done 2026-11-30):** a README gallery that shows what the product does, and example screens in the manual where they help; all taken from a demo instance with fictional data (`tests/Backdafuckup.Demo`) by one script, so they can be made again when the console changes
- **Data path view (user request 2026-11-27; spec `2026-11-27-1346-data-path-view`, in progress):** a running session shows the way of its data and metadata (sources, proxies, server, repositories, S3, tape) with Ø throughput per hop and the network interface it uses; condensed by default, expandable into a stage view and a network view; averages per 15 minutes instead of per-second data; the recording can be switched off
- **SQL Server, follow-ups:** differential backups; automatic restore tests (restore to a point in time into a test instance and `DBCC CHECKDB` on a schedule); mail/webhook alerts for chain breaks and RPO; availability groups and failover cluster instances; streaming fulls without staging space in the VM (VDI); resumable uploads; repository pack files for the many small log backup objects
- **Publish for file-level restore:** mount a restore point's volumes into a VM over the same loopback iSCSI as the SQL publish
- **VMware vSphere support (in progress since 2026-11-18, user request):** back up and restore vSphere VMs using only public vSphere APIs, with no VDDK and no Broadcom partner program
  - Spec `2026-11-18-1713-vsphere-provider`: snapshots and CBT through the vim25 Web Services API; disk data read and written through a Linux HotAdd proxy VM (`ReconfigVM_Task`); guest processing with our agent or VMware Tools quiescing; agent install through guest operations; restore and quick rollback (only the changed blocks written back)
  - Spec `2026-11-18-1713-vsphere-instant-recovery`: run a VM directly from a restore point over an NFS datastore served by the backup server, then Storage vMotion or discard
  - ExportSnapshot / ImportVApp: not planned for now (user decision 2026-11-18)
  - Spec `2026-12-10-1653-vsphere-without-hotadd-proxy-vm` (user request 2026-12-10, done 2026-12-11): proxy VMs the server deploys, updates and removes itself (kept or per run, Debian based), so that no proxy VM has to be set up by hand and a storage-snapshot job gets one for its first backup and verify mode. A reader over the public datastore HTTP interface (`/folder`) does not work for running VMs (spike S1: the host refuses their disks, even under a snapshot); it stays for the template upload and, optionally, powered-off VMs
  - Requires a paid vSphere licence on the customer side, since free ESXi blocks backup APIs
- **Hyper-V support (in progress since 2026-12-13, user request):** back up and restore Hyper-V VMs on standalone hosts and failover clusters, using only public Microsoft APIs (WMI v2, RCT through virtdisk.dll, VSS) and the open VHDX specification
  - Spec `2026-12-13-2014-hyper-v-support`: recovery checkpoints turned into reference points, incrementals from RCT, whole-VM restore and quick rollback, instant recovery over the host agent's loopback iSCSI target, Cluster Shared Volumes; the Windows proxy agent runs on each host and the server installs it itself
  - Windows Server 2016 or later
  - Done 2026-12-14 and live-tested on a two-node lab cluster (runbook Y1–Y10, Y12–Y15): push install and self-update
    of the host agents, inventory, full and RCT backups across live migrations, application-consistent backups through
    our guest agent in the VM (VSS) or Hyper-V's backup integration service, SQL Server log backups in a guest, restores
    as a new VM and in place (onto a CSV as an HA role; network adapters keep their device ids), file restore, copy jobs,
    tape, quick rollback under a safety checkpoint (RCT ranges, or a compare without change data), instant recovery from
    pass-through disks with migrate to production (VHDX files on the CSV, cluster role) through a host agent restart and
    a server crash, crash cleanup of interrupted backups, repositories on a host agent (a host reads its VMs' disks into
    the repository on its own node or sends them to another node's data port, not through the server), several VMs of
    one host at once
  - Computers restored as Hyper-V VMs (P2V): the VM definitions are checked on a host (generation 2 from UEFI,
    generation 1 from BIOS); a BIOS computer's backup restored and booted (runbook Y11)
  - Still open: a UEFI computer restored and booted as generation 2
  - Done 2026-12-14: a start that fails after a complete restore is a warning, not a failed restore (vSphere, XCP-ng
    and Hyper-V; the VM and its disks stay)
- **UEFI variables and vTPM in VM restores (done 2026-12-15, user request 2026-12-14):** a restored Windows VM whose
  boot manager is signed by the Windows UEFI CA 2023 did not boot, because the restore created a fresh NVRAM without
  that CA in the Secure Boot db; the vTPM and the VM-home encryption were lost too
  - Spec `2026-12-14-1553-uefi-nvram-and-vtpm`: back up the NVRAM (vSphere), check `VM.NVRAM` (XCP-ng) and the guest
    state file (Hyper-V); encrypted VMs with a vTPM come back with their original key material where the key provider
    still has the key, otherwise with a new vTPM and a warning; with no usable NVRAM and a boot manager signed by the
    2023 CA, the restore turns Secure Boot off and explains how to add the CA
  - Code done 2026-12-14 (tasks 3–8): the firmware state in the VM metadata; vSphere `.nvram` capture and write-back,
    encrypted VM homes with their original key (path 1) or a new empty vTPM (path 2), instant recovery with the saved
    UEFI variables; XCP-ng keeps `VM.NVRAM` in the exported metadata; Hyper-V guest state files with the vTPM imported
    on hosts that hold its guardian; the Secure Boot fallback on all platforms and for computers to VMs; restore point
    details, wizard hints and the manual (en and de) with the steps to turn Secure Boot on again
  - Live (runbook Q, 2026-12-15): vSphere, Hyper-V and the fallback passed; it found the FAT bitmap of computer
    backups (FAT counts it from its data area) and the instant recovery's UEFI variables file name (vCenter 7 names it
    after the VM), both fixed. Open in the lab: XCP-ng restores with a vTPM (Q7), a restricted vCenter account (Q5) and
    a tape copy (Q12)
- **Storage snapshots for vSphere and Hyper-V:**
  - vSphere (in progress, spec `2026-11-18-1713-storage-snapshot-backup`): the snapshot LUN is mounted on an ESXi host as a resignatured datastore and read through the HotAdd proxy; opt-in, our own VMFS6 reader reads it directly on the proxy
  - Hyper-V: the array's VSS hardware provider plus transportable shadow copies
- **More storage array plugins:** vendors to be decided; each must have a publicly documented snapshot API
- **File-level restore, follow-ups:**
  - search for files across a restore point (recursive)
  - versions of a file: the same path in all restore points of the VM (size, modification time, changed or not by
    comparing the file's chunk ids, so no data is read), with download and restore of a chosen version
    (user request 2026-11-02).
  - another VM as restore target in the console (the API already accepts one)
  - symbolic links, junctions and alternate data streams into Windows VMs
  - striped and thin LVM volumes, ReFS

## Backlog (technical)

- **Repository pack files (before the SMB/NFS/S3 targets and tape out; spec `2026-11-16-1804-repository-pack-files`, started 2026-11-16):**
  - **Problem:** today every chunk is its own file, about 500 KB compressed on average. A 10 TB repository holds about 20 million files.
    - Inodes are not the problem.
    - Operations over all files are slow: GC, verify, copying a repository offsite or to tape, SMB/NFS targets, S3 request costs.
  - **Plan:**
    - Bundle chunks into pack files (e.g. 64 MiB) with an index, as restic, Kopia and Borg do. Deduplication and forever-incremental stay.
    - The GC repacks (compaction).
    - Quick interim option: 4 MiB chunks (4× fewer files; coarser dedup and CBT).
  - **Comparison:** Proxmox Backup Server uses one file per chunk as we do. Commercial products often write large container files per job or VM; on S3 some write one object per block.
