# backdafuckup – how it works inside

> [!NOTE]
> The user manual is in [`docs/manual`](manual/index.md) and in the console under **Help**. This document is the
> developer reference: how backdafuckup works inside, with the technical detail the manual leaves out (formats, API calls,
> internal behaviour, lab verification). For tasks, follow the manual.

## Requirements

| Item | Notes |
|---|---|
| Backup server | Linux (systemd) or Windows Server, x64. Must **not** run in dom0 of an XCP-ng host. A VM in the pool or a separate machine both work. |
| .NET | Either publish self-contained (no runtime needed) or install the ASP.NET Core 10 runtime. |
| PostgreSQL | 15 or later, for the catalog (jobs, restore points, history). |
| Repository storage | A directory on a volume mounted on the backup server, e.g. an iSCSI LUN from an HPE MSA. |
| XCP-ng / XenServer | XCP-ng 8.3 or XenServer 8, with a pool admin account for the connection. |
| NBD network | Recommended: a pool network with the NBD purpose that the backup server can reach. Without it, backups fall back to the slower HTTP export. |
| Kubernetes (optional) | Clusters with a CSI driver that takes volume snapshots, and a container registry for the mover image. See [Kubernetes namespaces](#kubernetes-namespaces). |
| VMware vSphere (optional) | vCenter Server 7.0 or later and a Linux backup proxy VM. See [VMware vSphere](#vmware-vsphere). |

### Network ports

| From → to | Port | Used for |
|---|---|---|
| Browser → backup server | TCP 9555 (HTTPS) | Web console |
| Prometheus → backup server | TCP 9555 (HTTPS) | Metrics at `/metrics` (with a metrics token) |
| Guest agent in the VM → backup server | TCP 9555 (HTTPS) | Agent connection, self-update, file restore into Windows VMs. Outbound from the VM only. |
| Backup server → XCP-ng hosts | TCP 443 (HTTPS) | XAPI, HTTP export, restore upload |
| Backup server → XCP-ng hosts on the NBD network | TCP 10809 (TLS) | NBD disk reads |
| Backup server → vCenter | TCP 443 (HTTPS) | vSphere API |
| Backup server → ESXi hosts | TCP 443 (HTTPS) | Installing the agent through VMware Tools (file copy into the guest) |
| Backup proxy → backup server | TCP 9555 (HTTPS, WebSockets) | vSphere disk data and the proxy's control connection. Outbound from the proxy only. |
| Backup proxy → backup proxy | TCP 9556 (TLS) | The data port of a proxy that holds repositories: disks read on another proxy, copy jobs |
| Computer agent → backup proxy | TCP 9556 (TLS) | The same data port: computer backups into a repository on the proxy; without it they go through the server |
| Backup server → Windows VMs | TCP 445 (SMB) | Push installation of the agent |
| Backup server → file servers, domain controllers, DFS namespace servers | TCP 445 (SMB) | File restore to a network share, DFS referrals |
| Backup server → Linux VMs | TCP 22 (SSH) | File restore into Linux VMs |
| Backup server → PostgreSQL | TCP 5432 | Catalog (usually on the same machine) |
| Backup server → Kubernetes API servers | TCP 6443 (HTTPS) | Inventory, objects, snapshots, mover pods, hooks (exec) |
| Mover pods in a cluster → backup server | TCP 9555 (HTTPS) | Volume data of backups and restores, files of a file restore into a PVC. Outbound from the pods only. |
| Cluster agent → backup server | TCP 9555 (HTTPS, WebSockets) | For clusters reached through their agent: the control connection and one WebSocket per API connection. Outbound from the cluster only; then the server needs no route to the API server. |
| Backup server → container registry | HTTPS (the registry's port) | Pushing the mover image |
| Cluster nodes → container registry | HTTPS (the registry's port) | Pulling the mover image |

The backup server also needs DNS for the host names of pools, shares and VMs.

### Disk transports

Each job has a **Disk transport** setting (job editor → Storage → Advanced):

| Setting | Behaviour |
|---|---|
| Automatic (default) | NBD if the pool offers a reachable NBD endpoint, otherwise the HTTP export, with a warning in the session log. |
| NBD only | Fails the VM if NBD cannot be used. |
| HTTP export only | Always uses the HTTP export. |

- **NBD** (TCP 10809, TLS): reads each disk over several parallel connections and, for incrementals, only the changed blocks.
- **HTTP export** (`export_raw_vdi` over the XAPI HTTPS port 443): needs no network setup. It uses one stream per disk and transfers the whole allocated disk on every backup, also for incrementals. The repository still stores only new data.

The session log shows how the transport was chosen:
- the pool networks with NBD purpose and the hosts' IP addresses on them;
- the result of `VDI.get_nbd_info`;
- every NBD connection attempt, with address, port, host, network, duration and error;
- the HTTP request and the format of the exported stream.

The HTTP export uses the dynamic VHD format by default, so only allocated blocks are transferred. If a VHD stream is ever rejected, `"Xen": { "HttpExportFormat": "Raw" }` exports every byte of the disk unprocessed. The lab test `Http_export_vhd_matches_raw` compares both formats on your pool.

On a 1 Gbit/s link, one HTTP export stream reached about 60 MB/s on a test pool, roughly half the line rate. backdafuckup's own processing was not the limit: the VHD parser handles several GB/s.

### Parallel processing

A job processes several VMs at the same time ("VMs processed in parallel", default 2), and within a VM several disks ("Disks per VM processed in parallel", default 2). Each disk is its own stream: one HTTP export, or the configured number of NBD connections.

The VMs start in the order of the job's list: a free slot goes to the waiting VM highest in the list. Order means start order; a VM lower in the list can finish first.

### Settings per VM

A VM in a job can differ from the job (`job_objects.settings_*`, one nullable column per setting, null follows the job; `JobObjectDto.Settings` in the API). Only VMs of XCP-ng pools and vCenters have them.

- **Guest processing:** off for the VM (the job's switch stays the master: a VM cannot turn it on), the failure policy, the mode (VSS or SQL Server snapshot), the Windows credentials for the agent installation, the SQL Server account, copy-only.
- **SQL Server log backups:** on or off for the VM (on also when the job has them off; the job's full and system schedules apply), its own interval, and databases it leaves out besides the job's. The log backups of a VM run in one job only.
- **Disks:** all (the default), only the system disk, or all but a list (`settings_disks`, `settings_excluded_disks` as jsonb). The job has no setting of its own for this.
  - **The list** names each disk by its slot, its id, its name and its size, as `GET /api/connections/{id}/vms/{vm}/disks` reads them live from the platform: XCP-ng the VBD's device number and the VDI's uuid, vSphere the controller and unit and the UUID of the first disk of its chain. These are the ids a restore point records.
  - **Matching** (`VmDiskSelection.Choose`, Core): by id; by slot only when name and size still match, with a warning to choose the disk again. An entry whose disk is gone is named in a warning and ignored. A disk the list does not name, also one added later, is backed up. A choice that leaves no disk is refused before the snapshot.
  - **The system disk** is the disk the VM boots from (`VmDiskSelection.SystemDisk`), else the first disk; the session log names it. vSphere: `scsi0:0`. XCP-ng (`XenBackupSession.BootDiskKey`): an HVM VM (`HVM_boot_policy` set) boots from its first disk whatever the VBDs' `bootable` flags say, since XAPI reads them for PV guests only and tools set them on data disks too (Xen Orchestra on a data disk it adds when it creates the VM); a PV VM from the VBD marked bootable.
  - **XCP-ng** leaves the disks out of the snapshot (`ignore_vdis`), as `[NOBAK]`. Before XCP-ng 8.3, and with a snapshot with memory, the snapshot takes them and their snapshots are discarded unread.
  - **vSphere** cannot leave a disk out of a snapshot: the disk stays in the VM's snapshot (its delta grows while the backup runs), but it is not read and not hot-added to the proxy.
  - **Storage snapshots:** the grouping of VMs by array volume counts only the disks a backup reads.
  - **The guest:** the provider names every disk the restore point will not contain (left out by the job, `[NOBAK]`, not supported) to the quiescer (`IGuestQuiescer.LeaveOutDisks`), and the agent's prepare gets them as `LeaveOutDisks`. `bdfu-vss.dll` reads each volume's disks' ids (serial number, SCSI page 0x83 identifiers) and leaves a volume whose disks match out of VSS with the reason "on a disk left out of the VM's backup", like volumes on iSCSI disks: its databases are not in the restore point or the SQL catalog, and the SQL Server snapshot leaves them alone. Matching is by id only (XCP-ng "XENSRC <VDI uuid>", vSphere the UUID with `disk.EnableUUID`); the session warns when a volume's disks give no id or the agent is older.
  - **Restore points** list the disks left out with the reason (`Job`, `Marker`, `Unsupported`); a restore creates them empty. A disk taken in again has no chain yet and is read in full.
  - **Leaving them out at restore** (`LeaveOutDisksNotBackedUp` on a restore or an instant recovery, `VmRestorePlan.LeaveOutExcludedDisks`): vSphere builds the VM without them. XCP-ng's `import_metadata` needs every disk of the VM, so a restore imports it with a 1 MiB stand-in per disk and destroys the stand-in's VBD and VDI right after; an instant recovery attaches the (sparse) empty VHD for the import and detaches it. The import gives the halted VM's VBDs "currently attached" when the VM ran at the backup, and XAPI refuses `VBD.destroy` then: `XenImportedVm.DestroyVbdAsync` calls `VM.power_state_reset` first (database only). Refused with a resume from memory. `GET /api/restore-points/{id}` reads the manifest for `LeftOutDisks`.
  - **Restore to the original location:** the job's row moves to the restored VM, and its list follows the restored VM's disks by slot (the disks have new ids).
- **One resolver:** `EffectiveVmSettings.For` (Contracts) puts the VM's values on top of the job's; the backup, the SQL Server backups, the displays and the console all read a VM's settings from it. A snapshot with memory still turns guest processing off.
- **Saving:** `PUT /api/jobs/{id}` keeps a VM's settings when its entry has no `settings` (older consoles) and clears them with `{}`. Saving removes the SQL Server schedules of VMs that no longer have log backups, and a shorter interval applies at once.
- **Session log:** each VM with settings of its own gets one line, "Settings that differ from the job: …", with credentials by user name.

Parallel streams help as long as the network has room. On a 1 Gbit/s link (about 110 MB/s of data), two HTTP export streams already reach the line rate; more streams only share it. For NBD, keep the total number of connections in mind: VMs × disks × "NBD connections per disk" should not exceed the 16 connections XAPI allows.

### VM snapshots

- **One snapshot per storage at a time** (`"Xen": { "OneSnapshotPerStorage": true }`, the default): VMs on the same storage repository are snapshotted one after another. On shared LVM storage the storage manager handles snapshots one by one anyway; started together, each one takes as long as all of them. The wait happens before the guest is frozen and shows in the session log ("Waited 12.3 s for the snapshot of another VM on 'storage'"). Reading the disks still runs in parallel.
- **Disks left out (`[NOBAK]`):** a disk with `[NOBAK]` in its name (the same marker as in Xen Orchestra) is not snapshotted and not backed up, e.g. a scratch disk or the cloud-init config drive. A restore of the VM creates it again as an empty disk of the same size: on the storage chosen for it, at the original location on its original storage, otherwise next to the first restored disk. It needs XCP-ng 8.3 (`VM.snapshot` with `ignore_vdis`) to stay out of the snapshot; on older pools the snapshot takes it, and its snapshot is discarded unread. A job can also leave disks out per VM (see *Settings per VM*).
- **Free space:** before the snapshot every storage of the VM must have at least `"Xen": { "MinStorageFreePercent": 5 }` percent free (0 turns the check off). A snapshot takes space until it is released, and a full storage stops the running VMs and the storage's own coalesce. The VM then fails with the storage name, its free space and the limit; nothing is snapshotted and the guest is not frozen. The session log shows the free space of every snapshot.
- **Snapshot with memory** (per VM, the switch *With memory* in the job's VM list): the VM is backed up with `VM.checkpoint`.
  - **How it works:** XAPI pauses the VM, writes its RAM to a memory image (suspend VDI) on the VM's suspend storage, else the pool's, else the suspend storage of the host it runs on, captures all its disks and resumes it.
  - **What you get:** the disks match each other, and the memory image goes into the restore point (chip *RAM*). A restore can resume the VM where it was (see *Resume with memory* below), or boot it cold, which is like a power failure of the whole VM at one moment.
  - **Suspend storage:** the host's suspend storage is often its local disk. In the lab, 8 GiB RAM written to a local disk paused the VM for over 5 minutes, to a shared iSCSI storage (HPE Alletra) for 2 minutes. Give the VM (`xe vm-param-set uuid=<vm> suspend-SR-uuid=<sr>`) or the pool (`xe pool-param-set uuid=<pool> suspend-image-SR=<sr>`) a fast shared storage as suspend storage; the session log says when the image goes to a local storage.
  - **Costs:**
    - the VM pauses for the RAM write plus every disk; the session log names the pause, and the metrics `bdfu_snapshot_duration_seconds{kind="checkpoint"}`;
    - RAM-sized space on the suspend storage during the backup (checked like the free space above);
    - the compressed RAM image in every restore point, read in full each time.
  - **The guest's clock** stops during the pause. Windows does not always set it again afterwards (in the lab once yes, twice no), so it stays behind until its next time sync. A domain member more than 5 minutes off fails Kerberos: give such VMs a working time source (the domain hierarchy or NTP) and keep the pause short.
  - **Limits:**
    - `[NOBAK]` disks are captured too: they are not backed up, and their snapshots are removed;
    - such VMs get no guest processing (VSS), so their restore points have no SQL Server or Active Directory details. VSS cannot hold the writes through the pause: in the lab the freeze ran out and SQL Server's writer aborted its backups;
    - a VM that is not running gets a normal snapshot.
  - **Cleanup:** the memory image and the checkpoint are removed after the backup like any snapshot.

### Restore upload

Restores write each disk with `import_raw_vdi` over HTTPS to the pool master, or for local storage to the host that has it attached. By default the disk is sent as a dynamic VHD that contains only the 2 MiB blocks with data. Empty regions are neither transferred nor written. The session log names the target host and how much is sent, and the session page shows the restored and transferred bytes.

`"Xen": { "HttpImportFormat": "Raw" }` sends every byte of the disk instead. Use it if a host rejects the VHD upload. The lab test `Backup_and_restore_roundtrip` uses the format from `BDFU_LAB_IMPORT_FORMAT` (`Vhd` by default, or `Raw`).

### Enable NBD on a pool network

Backups read VM disks fastest over NBD (TCP 10809) with TLS:

```bash
xe network-list                                    # find the network UUID
xe network-param-add param-name=purpose param-key=nbd uuid=<network-uuid>
```

The backup server must reach that network on port 10809. Use `insecure_nbd` (no TLS) only in isolated test labs; in that case also tick "Allow unencrypted NBD" for the pool in the console.

If NBD connections time out ("no answer to the TCP connection"), the packets are dropped on the way, or the host's answers never come back. Check two things:
- **Firewall:** a firewall between the backup server and the hosts, or the hosts' iptables, may block TCP 10809.
- **Route back:** the hosts' interfaces in the NBD network need a route back to the backup server. Either they have a gateway, or the backup server has an address in the same subnet. An NBD network without a gateway, which no backup server is connected to directly, accepts no connections from outside it.

If NBD connections fail with "Connection refused", run these commands on a host. They show which network has the NBD purpose, which IP each host has on it, and whether `xapi-nbd` listens:

```bash
xe network-list params=uuid,name-label,purpose
xe pif-list params=host-name-label,network-name-label,IP
systemctl status xapi-nbd
ss -ltnp | grep 10809
```

### Changed block tracking (CBT)

backdafuckup enables CBT on every disk it backs up. While CBT is enabled on a disk, **storage live migration** of that disk is not possible. When a disk is reset, for example after a host crash, the next backup reads it in full.

**Migrations and host updates.** On XCP-ng a migration of a VM can reset its CBT, also within the pool and on the same storage, for example when hosts are evacuated for a rolling pool update. The previous backup's tracking data then no longer leads to the new snapshot. XAPI answers `SR_BACKEND_FAILURE_460 … Source and target VDI are unrelated`, and the backup reads the VM's disks in full, with a warning. The backups after it are incremental again. Another backup product with CBT on the same disks does not break the chain by itself: each product keeps its own tracking data.

When the chain of a VM breaks, the session log shows two kinds of warning:
- **Per disk:** XAPI's answer and the state of the chain. That is the previous backup's tracking data, this backup's snapshot and the disk, each with its type, format, storage, CBT flag and the time of the snapshot.
- **Once per VM:** what XAPI recorded since the previous backup's snapshot, found with `message.get` (VM_MIGRATED) and the hosts' `other_config:boot_time`. That is the VM's migrations (from which host to which, when) and the hosts' restarts. For example:

  ```
  Changed block tracking of app01: since the previous backup's snapshot (2026-11-06 15:01 UTC) XAPI recorded:
  host xcp-host-1 was restarted at 2026-11-07 08:50 UTC; app01 was migrated from host xcp-host-2 to host xcp-host-1 at 2026-11-07 08:55 UTC; …
  ```

  When XAPI recorded neither, the line says so and names the other causes: the disk moved to another storage, or CBT was turned off and on again. XAPI keeps only a limited number of messages, so on a busy pool older migrations may be missing.

Plan for one full read of the migrated VMs after each host update. With the HTTP export every backup reads the whole allocated disk anyway, so the time stays the same; with NBD the run after the update takes as long as a full backup.

Incremental backups need no setting. XAPI reports the changed blocks as a bitmap with one bit per 64 KiB block; one byte of it describes 512 KiB of the disk. backdafuckup reads every 512 KiB range whose byte has any bit set. That is right whatever the order of the bits within a byte is, and it reads exactly the chunks a bit-exact reading would when the repository's chunk size is a multiple of 512 KiB (the default is 1 MiB). XenServer documents the most significant bit as the first block; the storage manager (sm) turns blktap's bitmap into that order.

Only with chunks smaller than 512 KiB does a bit-exact reading save reads: set `"Xen": { "CbtBitOrder": "MostSignificantBitFirst" }`, after checking it on your pool with the lab test `Cbt_bit_order_spike` (see "Lab verification" below). A wrong value would make incremental backups miss changes, so leave it unset unless the test confirms it.

## Installation (Linux)

```bash
dotnet publish src/Backdafuckup.Server -c Release -r linux-x64 --self-contained -o publish/linux
sudo useradd --system --home /var/lib/backdafuckup backdafuckup
sudo mkdir -p /opt/backdafuckup /etc/backdafuckup && sudo cp -r publish/linux/* /opt/backdafuckup/
sudo cp deploy/linux/appsettings.example.json /etc/backdafuckup/appsettings.json   # edit the connection string
sudo cp deploy/linux/backdafuckup.service /etc/systemd/system/                      # adjust ReadWritePaths
sudo systemctl daemon-reload && sudo systemctl enable --now backdafuckup
sudo journalctl -u backdafuckup | grep "setup token"
```

Then open `https://<server>:9555`, enter the setup token and create the administrator. The server uses a self-signed certificate for its host name, its fully qualified name, `localhost` and its addresses. It is issued again with the same key before it expires and when the host's name changes (for example a data folder taken over from another server), so the agents, which pin its key, keep trusting it. To use your own, configure `Kestrel:Certificates:Default` or a full `Kestrel:Endpoints` section.

## Installation (Windows)

```powershell
dotnet publish src/Backdafuckup.Server -c Release -r win-x64 --self-contained -o publish\win
Copy-Item deploy\windows\install-service.ps1 publish\win\
# As Administrator:
.\publish\win\install-service.ps1
```

Configuration goes in `%ProgramData%\backdafuckup\appsettings.json`.

At its start the server waits up to 3 minutes for the catalog database (for example PostgreSQL still starting at boot) and logs each attempt with host and port; a wrong password or database name stops it at once.

To install or update a Windows server remotely from a Linux machine (SMB + WinRM, PostgreSQL included), see [`scripts/deploy/README.md`](../scripts/deploy/README.md).

## Guest agent (application-consistent backups)

XCP-ng / XenServer removed the quiesced snapshot in 8.1, so a VM snapshot is crash-consistent: like a power failure. For application-consistent backups of Windows VMs (SQL Server, Active Directory, Exchange, other VSS-aware applications) install the **backdafuckup agent** in the VMs and switch on **Guest processing** in the job (Advanced → Guest processing).

**How it works**
1. Before the snapshot, the agent gathers the VSS writer metadata (volumes, writers, SQL databases with their files). It goes into the restore point as `guest-metadata`.
2. Right before `VM.snapshot` the agent starts a VSS snapshot set. The writers flush and freeze. Then our own VSS provider (`bdfu-vss.dll`) holds the writes and reports "frozen".
3. The server takes the VM snapshot and thaws the guest right away. The session log shows the freeze, snapshot and hold times and the writer states.
4. **10 s limit:** Windows releases held writes after **10 seconds** at the latest (`VSS_E_HOLD_WRITES_TIMEOUT`). Only the VM snapshot runs inside that window, so it must finish within 10 s. Otherwise the backup is crash-consistent and the session ends with a warning, or the VM fails if the job says so.
   - XAPI snapshots the disks of a VM one after another, so the time grows with the number of disks. Measured on shared LVM storage (FC/iSCSI), one snapshot at a time: 7–9 s for a VM with one disk, 25 s for three disks, 47 s for four disks. The session log shows the time of every snapshot with the free space of its storages ("Snapshot … created in 8.1 s: 1 disk(s) on 'storage' (23.4 % free).").
   - What shortens it: fewer disks in the snapshot (mark disks without backup value with `[NOBAK]`, see [VM snapshots](#vm-snapshots)), and only one snapshot at a time per storage (the default).
5. **Copy-only:** the backup is a VSS copy-only backup (`VSS_BT_COPY`). The SQL Server backup chain (differential base, log backups) of other backup products stays untouched. Logs are not truncated. Domain controllers are the exception: they get a VSS full backup, so that AD records it (see [Active Directory](#active-directory)).

**Method "SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs"**

When the VM snapshot takes longer than VSS allows (see the 10 s limit above), choose this method in the job (Advanced → Guest processing) and a SQL Server account. For VMs with SQL Server 2022 or later it uses SQL Server's T-SQL snapshot backup instead of the VSS freeze:
1. VSS only gathers the metadata (databases, files, volumes), as above, and ends right away.
2. The agent suspends the writes of every user database with `ALTER DATABASE … SET SUSPEND_FOR_SNAPSHOT_BACKUP = ON` (with `(MODE = COPY_ONLY)` for copy-only backups, see *Backup type* below).
   - It does this database by database, each on its own connection. This also covers databases that `AUTO_CLOSE` has closed, the default in SQL Server Express.
   - Reads go on. Writes wait; the session log shows how many databases were suspended.
3. The server takes the VM snapshot, which may take as long as it needs.
4. The agent records the snapshot with `BACKUP DATABASE … WITH METADATA_ONLY`, which resumes the writes.
   - Each database gets a full backup of the chosen type in `msdb` (`is_snapshot = 1`, named "backdafuckup restore point …").
   - The snapshot backup metadata (`.bkm`) goes into the restore point with each database's position in it and its LSNs, and the agent deletes it in the guest.
5. If the snapshot fails, the agent resumes the writes without recording anything. It also resumes them if the server does not report the snapshot within 2 minutes (`Agent:SqlSnapshotHoldLimit`). If the agent stops or loses its connection to SQL Server, SQL Server resumes by itself.

**Backup type** (job setting *SQL Server backup type*):
- **Full backup (in the backup chain)**, the default for new jobs: a regular full backup.
  - Log backups and differential backups build on it, also those of other tools: the next differential backup of another tool is based on this snapshot.
  - For a database in FULL or BULK_LOGGED recovery that never had a regular full backup, it starts the log chain. Until then SQL Server frees the log at checkpoints as in SIMPLE recovery and refuses `BACKUP LOG` (error 4214). From then on only log backups free it, so the log grows until log backups run. The session ends with a warning naming these databases.
- **Copy-only backup (outside the backup chain):** changes nothing in the backup chains. Choose it for VMs whose SQL Server backups another tool takes with differential backups, or for backups kept apart from the chain. Log backups of an existing chain can still be restored on top of it, but it does not start a chain.
- With either type, the session warns about databases in FULL or BULK_LOGGED recovery that have a log chain but no log backup for more than a day (by any tool): their log grows.
- VSS backups are copy-only (domain controllers: full, see [Active Directory](#active-directory)), also for the VMs of this method that fall back to VSS.
- Jobs that used the SQL Server snapshot before this setting existed keep copy-only backups.

**VSS for all other VMs:** if the agent cannot suspend a single database, the same backup uses the VSS freeze, as with the method "VSS for every VM". The session log says why:
- the VM has no SQL Server, or only one older than 2022 (a note);
- the agent has not updated itself yet (a note);
- the SQL Server is 2022 or later, but no database could be suspended, e.g. missing rights (a warning).

A job can therefore hold SQL Servers and other VMs. If at least one database was suspended, the VM stays with the SQL Server snapshot; databases of other instances in it (e.g. an older SQL Server next to SQL Server 2022) are then crash-consistent with the reason.

What it means:
- **Consistency:** the SQL Server databases are application-consistent; files outside SQL Server are crash-consistent. The restore point shows *crash-consistent* (grey, not a warning) and a green *SQL-consistent* when every database was recorded; the SQL browser shows each database's own state.
  - The session ends with a warning if a database of a VM with the SQL Server snapshot could not be suspended (offline, missing rights).
  - System databases (`master`, `model`, `msdb`) cannot be suspended; restore them from a native SQL Server backup.
- **Writes wait as long as the snapshot takes.** On the shared LVM storage of the lab that was 25–47 s for three or four disks. Applications with the usual 30 s command timeout may see timeouts; a write whose client gave up is still committed afterwards. Keep the snapshot short with `[NOBAK]` and one snapshot per storage.
- **Account:** a Windows account or a SQL Server login that is `sysadmin` on the instances. Windows accounts log on in the guest; the agent never stores the account.
- **Edition:** works with SQL Server Express too (tested with SQL Server 2025 Express and 2022 Developer).
- The SQL Server service account writes the `.bkm` into the instance's backup folder (registry `BackupDirectory`, else `InstanceDefaultBackupPath`).

Restore points show their consistency under *Backups & Restore*:
- *application-consistent* (green): the guest held its writes for the snapshot.
- *crash-consistent* (grey): like after a power failure, what a backup without guest processing, or a SQL Server snapshot for the files outside SQL Server, promises.
- *crash-consistent* (orange, with the reason as its tooltip): less than the job promised: the guest could not be frozen, or the disks were captured one after another. The filter *Crash-consistent with a warning* finds them.
- *SQL-consistent* (green) when every SQL Server user database in the restore point is application-consistent (VSS or a SQL Server snapshot); *SQL 2/3 consistent* (orange) when some are not; *SQL 3* for restore points whose databases are not checked yet (older ones are checked once after the server starts). The system databases (master, model, msdb) do not count: a SQL Server snapshot cannot suspend them, so they are crash-consistent there by design, and SQL Server recovers them at start; the SQL browser shows their state.
- *RAM* for a snapshot with memory, and *AD* for a domain controller.

**VMs with two or more disks:** XAPI snapshots the disks of a VM one after another, each paused on its own, so they are captured seconds apart (about 8–12 s per disk on shared LVM storage). Unless the guest held its writes for the whole snapshot (application-consistent), such a restore point is not consistent across its disks, not even like a power failure. Data that spans disks may not match after a restore, for example a database and its log, or a volume over several disks. The restore point then says "The N disks were captured one after another over X s" and counts as crash-consistent with a warning. The session log names the gap, and the metrics count it as `bdfu_snapshot_disk_skew_seconds`. The result of the session does not change.

**Requirements**
- Windows Server 2016 or later, or Windows 10/11, for the .NET 10 build (self-contained, no runtime needed). Older systems such as Server 2012 R2 get the .NET Framework 4.8 build, which needs .NET Framework 4.8 installed.
- The VM reaches the backup server over HTTPS (port 9555). The agent connects outbound only; nothing has to be opened in the VM.
- The guest tools (XCP-ng or Citrix VM Tools) report the VM's IP addresses, which the push installation uses.
- The agent identifies its VM by the BIOS serial number, which XCP-ng sets to the VM UUID. No mapping is needed.

**Setup**
1. *Guest Agents → Settings*: enter the address under which the VMs reach the server, e.g. `https://backup.example.local:9555/`.
   - The agents pin the server's own certificate (SPKI SHA-256, the hash of its public key), so the self-signed certificate works, also after it was issued again with the same key.
   - With a certificate from `Kestrel:Endpoints`, Windows certificate validation applies. You can also configure pins with `Agent:ServerPins`.
2. **Push installation:** add an administrator account under *Windows Credentials*, select the VMs under *Guest Agents* and choose *Install agent*.
   - The server connects over **SMB 445** with NTLMv2 to the first reachable IP address of the VM.
   - It copies the agent to `C:\Program Files\backdafuckup Agent` (via `C$`, otherwise `ADMIN$`), creates the service **BackdafuckupAgent** (Local System, automatic start) and starts it.
   - If the .NET 10 build does not keep running, it replaces it with the .NET Framework 4.8 build.
   - An agent that is there already is replaced: its service is stopped and removed first. A file still in use (the VSS provider `bdfu-vss.dll` stays loaded in `dllhost.exe` for a while after a backup) is kept if it is the same, else renamed to `*.old`, which the agent deletes at its next start. If copying fails anyway, the old service is created again and started, so the machine keeps an agent.
   - A job with *Install the agent where it is missing* does the same during the backup.
3. **Without push** (group policy, software distribution): *Guest Agents → Download setup* gives a ZIP with both builds, `agent.json` and `Install-Agent.cmd`.
   - Run the script as administrator or Local System, e.g. as a computer startup script.
   - On a computer that already has the agent it returns at once (the agent updates itself); `--force` reinstalls.
   - The ZIP contains the enrollment secret: give only the computers that need it read access. *Renew secret* invalidates it for new installations.

**Accounts for the push installation**
- Domain accounts in the local Administrators group work directly: `DOMAIN\user` or `user@domain`.
- Local accounts: UAC filters network logons of local administrators. Only the built-in `.\Administrator` works without changes; other local accounts need `LocalAccountTokenFilterPolicy=1`, which weakens UAC.
- SMB signing is supported. If NTLM is blocked by policy, use the setup package.

**What the agent does on the guest**
- **Folder:** `%ProgramFiles%\backdafuckup Agent`, readable by SYSTEM and administrators only. It holds the program, `agent.json` (server address, pin, enrollment secret), `agent.key` (the agent's own key) and `agent.log`.
- **Service:** `BackdafuckupAgent`, with recovery set to restart. It registers the VSS provider "backdafuckup VSS provider" as COM+ application (Local System).
  - The provider only takes part in backdafuckup's own freeze. Other backup products keep using the Windows system provider.
- **Server connection:** a long poll to the server (one open HTTPS request). The server only offers the commands *info, prepare, freeze, thaw, abort*, *restore files* and *restart*. The agent runs no commands or scripts from the server; the only program it takes from the server is its own update (see *Self-update*).
  - *Restore files* writes the files that someone restores in the console into this VM, as Local System and with the permissions from the backup (see [File-level restore](#file-level-restore)). Only local fixed volumes are accepted, never the agent's own folder.
  - So every console user can write files into each VM with the agent (every user has one of four roles (see Users, roles and audit)). Give console access accordingly. The same holds for Linux VMs and the stored Linux credentials.
- **Self-update:** after a server update the agent downloads the new files (SHA-256 checked) and restarts. This never happens during a backup.
- **Restart:** an administrator can restart the agent from the console (*Guest Agents*, restart button); the agent answers first and then exits for its Windows service to start it again. It refuses while it works (a VM backup prepared or frozen, a computer or SQL Server backup, a restore, a publish, an Active Directory job).
- **Remove:** `"%ProgramFiles%\backdafuckup Agent\backdafuckup-agent.exe" uninstall` removes the service, VSS provider and folder.

**Endpoint protection:** a push installation looks like lateral movement to EDR products (file copied to an admin share, service created remotely). See the manual, [Guest agents → Microsoft Defender for Endpoint](manual/guest-agents.md#microsoft-defender-for-endpoint).

## Computers (physical machines)

The agent also backs up the computer it runs on: physical Windows workstations and servers, or a VM on a hypervisor this server does not back up directly. Every fixed disk is stored as an image, so the restore point is a whole computer (spec `agent-os/specs/2026-11-22-1608-computer-backup`).

- **Install** the agent under *Sources → Computers → Install the agent on computers*: host names or addresses and a Windows administrator; it is copied over SMB (port 445, the admin share `ADMIN$`; for a local administrator account Windows needs `LocalAccountTokenFilterPolicy`), and the session waits until the agent reports. Or use the setup package (*Guest Agents → Download setup*) by group policy or software distribution. An agent that runs in no VM of a connected pool is listed under *Computers* at its first contact ("discovered"). An agent in a VM can be added there by hand (*Add an agent's machine as a computer*), e.g. to test with a VM; its VM jobs are not affected.
- **The computer stays the same** when the agent is installed again or the computer is renamed: it is recognised by the Windows installation's `MachineGuid`, so its restore points stay one chain.
- **Jobs:** *Computers → New computer job* (or *New job for it* beside a computer without a backup), or *Backup Jobs → New job → Computers*. Computer jobs use a built-in connection that is not listed under *Virtualization*. Per job:
  - *What is backed up:* the whole computer (every fixed disk as an image), or *Folders*: absolute paths on each computer, one per line (`C:\Users`, `D:\Data`), with names or path ends to leave out (`*.tmp`, `AppData\Local\Temp`, wildcards * and ?). A folder backup takes shadow copies of only the folders' volumes and reads them file by file; a folder a computer does not have is left out with a warning. A file unchanged since the last run (same size, last write and change time, file id) is not read again; a changed file is read whole and its chunks deduplicated. Junctions, symbolic links and app execution aliases (`WindowsApps`) are recorded with their target, not followed. Only the folders' volumes are in the shadow copy, so a VSS writer whose data also lies on other volumes (e.g. SQL Server) notes that in the log as information; its files in the chosen folders are crash-consistent. Restores are files only (*File-level restore*: each volume appears as its drive, e.g. `C:\`, also *Restore into the VM* back onto the computer). ACLs, attributes and alternate data streams are not kept yet.
  - *VSS copy-only* (default on): other backup tools and SQL Server log chains are not disturbed. Off makes it a full VSS backup, so writers such as SQL Server and Exchange record it.
  - *Leave out USB disks* (default on). Removable media, mounted virtual disks, Storage Spaces and dynamic disks are always left out (with a note in the log).
  - *Background priority* (default on), an upload limit per computer, how long a run waits for a computer that is off, computers in parallel and retries.
  - *Catch-up* (default on): a computer that was off at the scheduled run (its task ends with a warning, "offline") is backed up as soon as its agent is online again, until the next scheduled run, at most the job's retries plus one more times. The session is called *(catch-up of N computers)*. A computer switched off just before the run (its agent reported within the last 75 seconds but does not take the backup within `Agents:MachineAcceptTimeout`, default 2 minutes) counts as offline too. Such a task is marked `offline` in the database. With *catch up after failures* (default off) a computer whose last try failed otherwise (or that was not tried) is caught up too; a try stopped by a user never is.
- **Sessions of computer jobs** run beside those of VM jobs, up to `Engine:MaxConcurrentComputerBackupSessions` (default 2) at once, so a run that waits for computers does not hold back the VM jobs. The agent reads one disk after the other.
- **How a run works:**
  1. The server asks the agent for a backup. The agent takes shadow copies of the computer's volumes with Windows' own VSS provider, with all VSS writers (SQL Server, Active Directory, the registry …).
  2. For each disk it reads the partition table and the partitions without a file system live from the disk, and the volumes from their shadow copies. Only clusters in use are read; free clusters and the page, swap and hibernation files are stored as zeros.
  3. It hashes every chunk and offers it to the server. The server asks only for chunks that are neither in the previous restore point nor anywhere in the repository; the agent compresses and sends just those. It also asks for a few known chunks per disk and checks them, to catch an agent that hashes wrongly.
  4. Once the restore point is committed, the agent completes the VSS backup and drops the shadow copies.

  Every run therefore reads all data in use on the computer (there is no change tracking driver), but sends only what changed. The log shows *read in full and compared by hash with the previous restore point*.
- **Repository on a backup proxy** (disk images and folders; spec `agent-os/specs/2026-12-03-1937-agent-direct-to-proxy`): the chunks go from the agent straight to the proxy's data port (TCP 9556); the server keeps the offers, the disk index or file tree and the commit.
  - **Grant:** when the server hands a disk to the agent (`next`), it adds `Direct`: the proxy's data port addresses, the SHA-256 of its TLS key, and a one-time token from the proxy for the restore point being written (claimed within 5 minutes, void when the server's writer ends). Only if the agent announces `machine-direct-v1` and the proxy `agent-upload-v1`; otherwise the log says once why the data goes through the server. Addresses in a subnet of one of the computer's addresses come first, then the proxy's order; link-local ones are left out.
  - **Connection:** the agent connects to all addresses at once (3 s) and takes the first in that order that answered; TLS accepts only the named key. After the preamble (`BDFUAGU1`, the token) it sends frames (sequence, chunk id, record length, the chunk's stored record); the proxy decodes each record, checks it against its id, stores it into the lent restore point and answers (stored, already present, or refused with the reason, which ends the connection). At most 32 MiB are unanswered.
  - **Check:** the agent reports the answered chunks (`POST disks/{key}/stored`, every 256 chunks or 10 seconds and at the end of the disk). The server checks over its own repository connection that the repository holds them (ids only) and counts them; it asks again for any it does not find, which the agent reads again and sends through the server. The disk index names only chunks the server found.
  - **Fallback:** no address answers, another key, a refused token, a refused record, or a broken connection: the agent reports it (`POST disks/{key}/direct`), the log shows a warning with each address and its error, and the rest of the disk and the following disks of the run go through the server (records sent and unanswered first). The next run tries again.
  - **Data path:** the disk's flow changes from *computer → server → repository* to *computer → proxy (data port) → repository* when the agent reports the address that took the data.
  - **Firewall:** a Windows proxy adds its rule itself; a Linux proxy opens the port in ufw or firewalld when one is active (through `systemd-run`), and logs the command to run by hand when it cannot.
  - **Folders:** an agent that announces `machine-tree-chunks-v1` gets a chunk size with the tree (`next`) and cuts each file's content itself, from the file's start at the chunk size, the way the server would: a whole chunk of a hole and a chunk of zeros are the zero id, a file of at most 512 bytes without a chunk goes as a piece (inline in the listing). The tree stream names each chunk (`K`: running number, SHA-256, length) instead of carrying the content; the chunks are offered, uploaded and checked like a disk's (`trees/{key}/offers`, `chunks`, `stored`, `direct`), directly to the proxy when granted. A ledger on the server pairs each named chunk with its confirmation (present at the offer, received, or found after the proxy stored it); the agent ends the stream only once all its chunks are confirmed, and a tree that names a chunk the repository did not get fails, naming the file. The tree is the same as the server would cut from pieces; an older agent still sends pieces.
  - **Stamps (folders):** an agent that announces `machine-tree-stamps-v1` gets `stamps` with the tree and the previous tree as `BDFUPRV2` (the tree's stamp kind and volume identity, then each file's stamp). It takes a file over only when size, times, file id and stamp are the previous run's. The stamp (16 bytes) comes from the shadow copy: on NTFS the first half of a SHA-256 of the file's record (`FSCTL_GET_NTFS_FILE_RECORD` on the shadow copy's volume, with the extension records of a resident attribute list) with the log sequence number, the update sequence array and the last access times set to zero (`ntfs-record-v1`); on ReFS the file's change journal number (`usn-v1`). The identity is the volume's serial number and change journal id. The stream starts with `N` (kind, identity, a warning and a note for the log), then sends `G` (file read: why, stamp) and `T` (unchanged, with stamp); the listing keeps stamps (`BDTL` v2, only when a listing has one) and the manifest the tree's `ChangeDetection`. A previous tree of another kind or identity, or without stamps, makes the agent read every file once; a file system without file records (FAT) compares size and times with a warning; a volume whose records cannot be read is read in full with a warning. Windows writes registry hives without new times; their record changes, so they are read again.
  - **Always read and full read (folders):** the request carries `alwaysReadMasks` (job setting, masks as the exclude masks; new jobs `*.ost`, `*.pst`, `*.sqlite`, `*.db`). The Windows source adds the loaded registry hives on its volume: the values of `HKLM\SYSTEM\CurrentControlSet\Control\hivelist` whose `\Device\HarddiskVolumeN\` is the volume's (`QueryDosDevice` of its `Volume{…}` name), each with its `.LOG`/`.LOG1`/`.LOG2` and `{…}.TM.blf`/`.regtrans-ms` files. Such a file is read when it would otherwise be taken over (reason `Always`). Every tree in the manifest records `allReadUtc` (when its run, which took no file over, started); a folder job's run whose previous tree's full read is `fullReadDays` old (less two hours, unknown counts as due) sends no previous tree and logs the periodic full read.
  - **Changed files and companions:** `GET /api/file-restore/mounts/{id}/changes?volume=…&limit=` diffs the volume's tree with the same tree in the previous available restore point of the same job, object and copy job (`FileTreeDiff`: listings merged by name, a listing with the same reference skipped whole, files compared by content reference; at most 10,000 listed, counts complete). The browser offers a ticked file's companions from the same folder (`FileCompanions`: `.LOG`/`.LOG1`/`.LOG2`, `{…}.TM.blf`/`.regtrans-ms`, `-wal`/`-shm`/`-journal`).
- **Consistency:** application-consistent when every VSS writer reports success; a failed writer makes the restore point crash-consistent with a warning.
- **Files and folders:** *File-level restore*, as for VMs (the images are ordinary disks with partition tables and NTFS volumes; BitLocker volumes are stored readable, as they were read through the unlocked volume). *Restore into the VM* writes them back onto the computer through its agent.
- **As a VM (P2V):** *Backups → restore point → As a VM (XCP-ng or vSphere)*. A new VM in an XCP-ng pool or a vCenter; the computer is not touched.
  - **Hardware:** the computer's CPUs (in one socket: Windows client editions use at most two sockets) and memory, changeable; UEFI or BIOS as the computer booted, Secure Boot if it had it.
  - **vSphere:** guest OS from the Windows version (Windows 11 as "Windows 10 or later", so vSphere 7 knows it), disk controller LSI Logic SAS by default (or SATA, VMware Paravirtual, IDE), network adapter E1000E by default (or E1000, VMXNET3). Paravirtual and VMXNET3 need VMware Tools on the computer first. The VM needs a folder and a resource pool (or a host).
  - **XCP-ng:** the VM is a clone of the pool's template for the Windows version (*Windows 11*, *Windows 10 (64-bit)*, *Windows Server 2022 (64-bit)* …, else *Other install media* with a warning), with an empty CD drive for the guest tools. Windows sees its disks on emulated IDE (the first three) until the XCP-ng guest tools are installed. Secure Boot needs the pool's UEFI certificates (`secureboot-certs install`); without them the VM starts without it, with a warning. Disks over 2040 GiB do not fit VHD storage.
  - **Boot fixup** (default on): a Windows that only knew its own controller (NVMe, Intel RST) stops with INACCESSIBLE_BOOT_DEVICE on a virtual one. The restore therefore changes the restored disk's SYSTEM hive: the inbox drivers of virtual controllers (`pciide`, `intelide`, `atapi`, `storahci`, `LSI_SAS`, `stornvme`) start at boot and their per-boot overrides (`StartOverride`) are removed. The bytes are written into the hive's own clusters on the way to the target; the restore point is not changed. A hive that was not clean at the backup (changes still in its log) is left as it is, with a warning. On a domain controller the hive also marks Active Directory as restored from a backup, so it restores non-authoritatively at the first start. A Windows that ran on XCP-ng or XenServer with the Xen PV drivers (e.g. a VM of a pool backed up as a computer) stops with bug check 0xDEAD in `xen.sys` on any other hypervisor: restored into a vCenter, its Xen boot drivers (`xenbus`, `xenfilt`, `xenvbd`, `xendisk`) are switched off and `xenfilt` is taken out of the device classes' filters; restored into XCP-ng they stay.
  - **Network:** each of the computer's network adapters needs a network of the target. They start without traffic by default, since the VM comes up with the computer's name and addresses: vSphere NICs disconnected, XCP-ng VIFs with locking mode *disabled* (set it to *network default* in Xen Orchestra). The VM gets new MAC addresses.
  - Bare-metal restore follows.
- **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V):** *Backups → restore point → Instant recovery as a VM*, as for VMs ([Instant VM recovery](#instant-vm-recovery)). The VM is built from the computer's facts like a restore as a VM (vSphere: LSI Logic SAS, E1000E; XCP-ng: the pool's template for its Windows), and the boot fixup goes into the instant recovery's overlay before the VM starts; the backup is not changed. Each of the computer's network adapters needs a network. Hardware choices follow.
- **Security:** a BitLocker volume is read through the unlocked volume, so its data lies in the repository unencrypted. Protect the repository accordingly.
- **Limits** (phase 1): Windows only (Linux and macOS follow); dynamic disks and Storage Spaces are left out.

## Home

The home screen shows what needs attention, what runs now and next, and how full the repositories are. It refreshes when a session changes and once a minute.

**Cards** (each user picks them and their order under *Customize*):
- **Key figures:** the VMs of the last 24 hours by their latest result, protected VMs, the share of VMs whose newest restore point is under 24 hours old, repository space with the fullest repository's days left, and the infrastructure that is online.
- **Needs attention:** failures and warnings first, each linked to its page. It lists:
  - VMs whose last backup failed (with **Retry**, which backs up only that VM);
  - missed and unprotected VMs;
  - repositories with less than 15 % free or less than 14 days left;
  - offline proxies, guest agents and extents, and unreachable connections and storage systems;
  - experimental readers that are switched off or in verify mode;
  - tape requests and pools without a usable tape;
  - instant recoveries whose space for changes is nearly full;
  - SQL log backups that are late.
- **Running now:** sessions with progress and the VM they work on; instant recoveries.
- **Today and tonight:** a time line of the runs of the last day and the plans of the next, one lane per job, with a line at now.
- **Next 24 hours:** backup and tape jobs, SQL Server full and system backups, log backups as one line, and scale-out rebalance windows. Each comes with an estimated duration: the median of the job's last five whole successful runs. Maintenance runs after events (retention, deletes), so it has no plan of its own.
- **Repositories:** space and growth per week. The server records every repository's space once an hour and keeps 400 days. Growth compares today with a week ago (or with the oldest day while the history is shorter), and days left are shown while the repository grows. The card says when the history has just started.
- **Infrastructure:** connections, backup proxies, storage systems, tape libraries and guest agents, each with what is down.
- **Recent sessions** and **Quick actions**.
- **Optional cards:** Restore point age (VMs by the age of their newest point, the oldest five), Instant recoveries, Storage snapshots (the storage systems and their readers), Tape and SQL Server.

**Layouts:**
- **Overview** (the default): the cards in a grid.
- **Timeline:** tonight as a plan from 18:00 to 08:00, with tabs Today and Week. Each job's last run is drawn as a shadow under its next plan. Beside it: what is up next, when the planned work ends, and what needs attention.
- **Status wall:** dark and large. **Full screen** opens `/wall`, the same board without the menu, for a screen in the office; it refreshes itself every 30 seconds.
- **Compact list:** one line per card with its key figure; a click opens the card in place.

Density (comfortable or compact) changes the spacing.

**Customize** (button on the home screen, `/home/customize`):
- Pick the layout, the density and which cards show in which order, with a preview.
- **Only me** saves it for your user, on every device.
- **Default for everyone** (administrators only) is the layout of every user who has none of their own. **Use the default** forgets your own layout.

The API is `GET /api/home?cards=…` (the sections of those cards only), and `GET`, `PUT` and `DELETE /api/home/layout` plus `PUT /api/home/layout/default`.

## Repositories

A repository is a directory on a volume mounted on the backup server, a directory on a backup proxy, or a folder of a
bucket on S3-compatible object storage (see *S3 repositories*). It describes itself (`repo.json`), so it can be added to
another installation and its restore points are imported again.

*Backup Infrastructure → Repositories* shows a section per kind, each with the columns that fit it: *On the backup
server* and *On backup proxies* (path, proxy, space, restore points, storage format), *S3 object storage* (bucket,
endpoint, who reaches it, quota, protection, repacking) and *Scale-out* (each scale-out with its extents' space, and its
extents below). Above them, tiles sum up the repositories, the used space with a limit, the restore points and what needs
attention: offline, 80 % full or more, in maintenance, or still one file per chunk. The filter shows one kind, or only what
needs attention.

### Repository format and pack files

The byte-level format (every file, header and field, with diagrams, examples and a reader in Python) is documented in
[repository-format.md](repository-format.md).

New repositories keep their chunks (the deduplicated, compressed pieces of disks, file trees and SQL Server backups) in **pack files** of 64 MiB (format 2; format 3 when encrypted or with Object Lock). Repositories made by versions before pack files keep one file per chunk (format 1). About 20 million chunk files per 10 TB make garbage collection, verify, copies and tape slow; packs bring that down to a few hundred thousand files.

| Path in the repository | Content |
|---|---|
| `packs/<hh>/<id>.pack` | Chunks, written once. Each pack ends with a list of its chunks, so the index can always be rebuilt from the packs. |
| `index/` | Which chunk is in which pack and where. Rebuilt from the packs when it is damaged or missing. |
| `incoming/` | Packs being written. When the repository opens after a crash, their complete records are kept (the pack gets its trailer and moves to `packs/`); a pack without a complete record is deleted. |
| `chunks/` | Format 1: one file per chunk. In a converted repository, chunks that are not packed yet. |
| `restore-points/`, `sql-backups/` | Manifests and indexes, as in format 1. |

- **Pack size:** chosen when the repository is added (*Pack file size*, 16–512 MiB, `PackSizeMiB` in the API). 64 MiB suits most repositories; 256 MiB means fewer files for repositories that are copied to tape or network storage.
- **Memory:** the index keeps about 1.6 bytes per chunk in memory (about 32 MiB for 20 million chunks). A garbage collection needs about 16 bytes per referenced chunk while it runs.
- **Older versions:** a repository in format 2 cannot be opened by a version of backdafuckup that does not know pack files. That version refuses it at open ("Repository format version 2 … is not supported") and changes nothing in it.

**Converting an older repository.** *Backup Infrastructure → Repositories → ⋮ → Convert to pack files…* (`POST /api/repositories/{id}/packs`) starts a maintenance session:
1. It switches the repository to format 2. New backups write packs from then on and reuse the existing chunks.
2. It runs a garbage collection.
3. It moves the chunks that restore points and SQL backups use into packs, newest restore points first, so that each restore point's chunks lie together. A chunk file is deleted only after its packed copy is on disk.

One run packs for at most 4 hours (`Engine:PackLooseMaxDuration`) and queues the next run when it is not finished; backups go on meanwhile. The repository's *Storage* column says "packing old chunks" until it is done. There is no way back to format 1. Convert a copy of the repository first when it matters.

**Garbage collection with packs.**
- It deletes packs that hold no chunk in use.
- It repacks packs where at least 20 % of the bytes are no longer used (`Engine:RepackUnusedPercent`): the chunks still in use are copied into a new pack, then the old pack is deleted. At most 256 GiB are copied per run (`Engine:RepackMaxBytesPerRun`); the rest waits for the next run.
- It combines small packs (left by frequent SQL log backups).
- The session log and `bdfu_repository_unused_bytes` show what stays unused until a later run. Restores and backups keep running while it works.

**Damage and recovery.** The server log (and Loki) has a warning for each problem found when a repository is opened:
- a damaged index, which is rebuilt from the packs;
- packs that the index did not cover yet, which are indexed (after a crash);
- a pack whose list of chunks is damaged. Its chunks are not used, and the pack is kept for inspection: no data is deleted for this reason;
- packs that the index names but that are gone. Their chunks are missing.

A verify of the restore points names the chunks that are damaged or missing, with the pack file and the offset.

### Repositories on backup proxies

A repository can live on a backup proxy instead of the backup server: on a volume of the proxy's machine (an LUN of the storage the proxy reaches over iSCSI or FC). The proxy's agent is then the repository's only owner; the server reaches it through the proxy, and the data of restores, verifies and garbage collection is read there.

- **Add:** *Repositories → Add repository → On: proxy …* with a path on that machine (Linux `/srv/backup/repo1`, Windows `R:\repo1`). Only proxies whose agent can hold repositories are offered (*Backup Proxies* shows *repository-v1*; older agents get it with their next update). If the directory already holds a repository, it is imported with its restore points. The list shows *on proxy …*.
- **Connection:** while a proxy holds repositories, its agent keeps a repository connection to the server (four WebSockets, outbound from the proxy like its other connections). The proxy offline means its repositories are *Offline*: backups into them fail with the reason ("proxy … is not connected"), and they come back when it reconnects.
- **Frames:** a request or answer is one frame. Every side takes frames of up to 17 MiB; uploads and the disk and file tree indexes a reader asks for (`pieces`) travel in pieces below that. Sides from 2026-12-07 announce in each frame's header (byte 11, before always 0) that they take frames of up to 1 GiB, and send larger frames only to a side that announced it: the files of a restore point with its indexes, chunk lists and the like (32 bytes per chunk, so 17 MiB are passed at about 540 GB of disks with 1 MiB chunks). Towards an earlier side such a frame is refused before it is sent ("… exceeds the limit of 17825792: the other side has not announced larger frames …"); the connection goes on.
- **Backups through the server:** for sources the proxy cannot read itself, the server reads them as before and sends only what the repository lacks: it asks which chunks the repository holds already (they are then protected for the backup; the questions of the parallel reads travel together, a few round trips for many chunks) and sends the others compressed; the proxy checks every chunk's hash before it stores it. The same holds from proxy to proxy.
- **Backups on the proxy (direct):** when the proxy that holds the job's repository can read a disk itself, the disk is backed up on that proxy: it reads the disk, hashes, deduplicates, compresses and stores it, and writes its index; the server keeps the snapshot, change tracking, guest processing and the catalog, and gets only the counters. The session log says "backed up on proxy …, … into the repository it holds: its data does not pass this server". The proxy reads:
  - **vSphere disks hot-added to it** (transport *hotadd-direct*). For such jobs the proxy that holds the repository is chosen first for HotAdd, if its host sees every datastore of the VM; otherwise another proxy reads the disks, the log says why, and the data goes through the server.
  - **Disks on an array snapshot LUN presented to it** (*Backup from storage snapshots*; transport *array-lvhd-direct* or *array-vmfs-direct*). The proxy that holds the repository is chosen first to read the array snapshot, if it has SAN access, a host object of the array lists its initiator and it reaches the array's iSCSI addresses; otherwise the log names it and why ("Proxy …, which holds the repository, does not read from …"). The server still opens each disk on the LUN through the proxy to find and check it (metadata only), and runs verify mode there; the check of unchanged regions after each backup runs on the proxy.
  - **XCP-ng disks over NBD** (transport *nbd-direct*): the server hands the NBD endpoints XAPI offers for the snapshot disk (address, export, the host's certificate key, pinned) to the proxy, which connects to the pool's hosts itself. The proxy needs a route to the pool's NBD network (TCP 10809). If it reaches none of the endpoints, the log says so with each endpoint's error, and for an hour after that it is not asked again for disks of that pool (each try costs the connect timeout of every endpoint, 10 s each). Then another proxy that reaches the pool's NBD reads the disk and sends it to the holder through its data port ("backed up on proxy …, which reads it over NBD and sends it to proxy … directly"): any connected proxy whose agent says *direct-sources-v1* and *proxy-to-proxy-v1*, in turn, or only those in the job's list of backup proxies. If none can, the server reads the disk ("no proxy reads it over NBD for …: it is read by this server").

  - **Disks read on another proxy** (proxy to proxy): when the disk is open on one proxy (hot-added to it, or on an array snapshot LUN presented to it) and the job's repository is on another, the reading proxy backs it up itself and writes into that repository through the other proxy's **data port** (TCP 9556). The session log says "backed up on proxy …, which sends it to proxy … directly, into the repository held there: its data does not pass this server". How it works: the server asks the repository's proxy for a one-time token to the restore point being written (it is good for one connection, which must come within 5 minutes, and only while that restore point is being written); the reading proxy connects with it, checking the port's TLS key against the one the server got from that agent (each agent makes a new key when it starts); that connection may only write chunks and disk indexes into this restore point and read the indexes of its base. The reading proxy opens no tunnel to the server for such a disk unless the server has to read it after all. The data port is open only while the proxy holds repositories; on Windows the agent adds a firewall rule for it (`backdafuckup-proxy-data`, inbound TCP 9556 for its program); on Linux, a host firewall must let it through. Another port: `Environment=BDFU_PROXY_DATA_PORT=…` in the service (a drop-in on Linux, the service's environment on Windows). If the reading proxy cannot reach the port (or its token is refused), the log says why per address and the disk goes through the server; for an hour after that, the server does not try that pair of proxies again.

  A proxy reads sources itself when its agent says *direct-sources-v1* (*Backup Proxies*) and, for a job with a fixed list of backup proxies, when the list includes it. When the proxy cannot read a disk after all (its agent refuses the chain or the datastore), it says so before anything is written and the server reads the disk. The agent carries the VMFS reader's native library inside its one file and writes it next to the program (`native/<hash>/`) the first time it reads a VMFS datastore.
- **Restores:** everything a repository on the server offers: whole VMs and Kubernetes namespaces, browsing and restoring files, SQL Server restores, publishing and exports, Active Directory explores and instant recovery. The server reads the chunks it needs from the proxy over the repository connection (a file browser or an instant recovery VM reads chunk by chunk, so the network between the server and the proxy is in its path), and checks each; instant recovery is served by this server's NFS export as usual. Restore points can be brought into it (restores from tape into a repository): the server sends the stored chunks the repository lacks and the restore point's files, the proxy checks every chunk and writes the manifest under the new id. A repository on a proxy can be an extent of a scale-out repository (see *Scale-out repositories*).
- **Verify and garbage collection** run on the proxy; their progress shows in the session as usual.
- **A broken connection while a restore point is committed:** the restore point stays *creating* and is completed (if the proxy committed it) or removed when the proxy is back, so no restore point is left outside the catalog.
- **Agent updates** wait while a repository on the proxy is in use: the server offers the update again every 5 minutes while the proxy stays connected, so it is taken once the repository is idle.
- **Removing** the repository closes it on the proxy (the data stays, it can be added again); with the last one gone, the agent closes its repository connection. A proxy that holds repositories cannot be removed. *Renew install* voids the agent's key and ends all its connections, the repository connection included: its repositories are offline until the agent is installed again.
- **The directory on Linux:** the agent's service may write only to the paths its unit allows (`ReadWritePaths`, e.g. `/opt/backdafuckup-proxy`), and to its repository disks.

#### Repository disks (Linux proxies)

The proxy's agent can make a LUN of your storage a disk for repositories, so nobody has to log in to the proxy: an iSCSI target that allows only this proxy's initiator (its name is on *Backup Proxies*), e.g. a Synology or MSA target.

1. *Backup Proxies → the proxy's disk icon → Allow*. Off by default: until then the proxy logs in to no target and formats nothing.
2. Enter the target's IQN and portal (address, or address:port) → *List the target's LUNs*. The agent logs in (not yet at boot) and lists the target's LUNs. Only a blank one can be chosen: no file system, partition table or other signature (`blkid`), no partitions, not in use (LVM, multipath, mounted), and its first and last MiB all zero. Each other LUN says why not.
3. Choose the LUN, give the disk a name (up to 12 characters: a–z, 0–9, `-`) → *Show what it will do*: every command and file, nothing is changed.
4. Type the last 6 characters of the LUN's serial → *Prepare the disk*. The agent checks the LUN again right before it writes, then, as a transient systemd unit outside its own sandbox:
   - sets the target's node to log in at boot (`node.startup=automatic`, this target only) with a longer iSCSI timeout (`node.session.timeo.replacement_timeout=600` instead of 120 s), and enables `open-iscsi.service` (`iscsi.service` on RHEL);
   - makes one GPT partition and an XFS file system labelled with the name (`mkfs.xfs -K`: a new thin LUN needs no discard);
   - creates the mount point `/srv/backdafuckup/<name>` and makes it immutable (`chattr +i`): while the disk is not mounted, nothing can be written there on the system disk;
   - writes a mount unit (`What=/dev/disk/by-uuid/…`, `_netdev,noatime,nofail`, after the iSCSI login) and a drop-in for `backdafuckup-proxy.service` (`ReadWritePaths=-/srv/backdafuckup`, after the mount; the parent, so that the agent still starts while a disk's file system is shut down), enables and starts the mount;
   - records the disk in `/etc/backdafuckup-proxy/repository-disks.json`, and restarts the agent so that its service may write there.
5. *Repositories → Add repository → On: proxy …*: the proxy's repository disks are offered as paths.

**Path loss.** While the LUN is unreachable, I/O to it waits for up to 10 minutes (the agent keeps this timeout on the disks' targets and their sessions, also for disks prepared before): a NAS reboot or update only pauses a backup. After longer, the I/O fails, the backup fails with an I/O error, and XFS shuts the file system down. The disk then shows "its file system was shut down after I/O errors"; once the LUN answers again, the agent mounts it again by itself (a transient unit stops the agent, remounts the disk, which replays the XFS log, and starts the agent; at most every 10 minutes per disk). Check it afterwards with `xfs_repair -n` if you like (on the unmounted partition).

A repository on a repository disk opens (and is created) only while that disk is mounted with its own file system; otherwise the repository is offline with the reason ("not mounted", "another file system", "the file system does not answer"). The server asks each proxy with repository disks for their state every minute: a repository on a disk with a problem shows *Offline* under *Repositories*, with the reason ("repository disk nas1 on proxy …: its file system was shut down after I/O errors"), the metric `bdfu_proxy_repository_disk_up` is 0 and the alert *BackdafuckupRepositoryDiskDown* fires after 10 minutes. The disk's state is on *Backup Proxies* (a chip per proxy, details in the disk panel). After a reboot the agent starts after the mount, or after it failed: then it reports the disk as not mounted (`systemctl status srv-backdafuckup-<name>.mount`).

If a step fails halfway (e.g. `mkfs.xfs` after `parted`), the LUN is no longer blank and is refused from then on: wipe it on the storage (or `wipefs -a` on the proxy) before trying again.

**Removing a repository disk** (*Backup Proxies → disk panel → Remove…*, `POST /api/proxies/{id}/repository-disks/{name}/remove`): refused while a repository of the catalog lies on it (remove that under *Repositories* first). *Show what it will do* lists the steps; typing the disk's name runs them, as a transient unit again: `systemctl disable --now` its mount unit (unmounted, no longer mounted at boot), the unit and the drop-in removed, `chattr -i` and `rmdir` of the mount point, and, unless another repository disk uses the target, `node.startup=manual` and a logout from it; out of `repository-disks.json`; the agent restarts. Nothing is written to the LUN: its data stays, and the LUN is refused as not blank if you prepare it again (wipe it first).

#### Repository disks (Windows proxies)

The same steps in the console. On Windows the agent (LocalSystem) does it itself: it adds the portal and connects the target (the scan's session is not kept over a reboot), lists the target's disks (blank: partition style RAW, no partitions, not the boot or system disk, first and last MiB zero), and when you prepare one:

- makes the session persistent (`Register-IscsiSession`: reconnected at boot);
- checks the disk once more (still RAW, same size), sets it online and writable (the SAN policy *OfflineShared* keeps new shared disks offline; a disk brought online stays so);
- `Initialize-Disk -PartitionStyle GPT`, one partition with the highest free drive letter (Z: downwards, not below F:), `Format-Volume` with ReFS and 64K clusters (NTFS 64K on client editions and before Windows Server 2019), the name as label;
- lets the agent's service start after the iSCSI initiator (`sc.exe config backdafuckup-proxy depend= …/MSiSCSI`, keeping its other dependencies);
- records the disk (drive letter and volume name) in `%ProgramData%\backdafuckup-proxy\repository-disks.json`.

A repository on the disk opens only while that very volume (by its volume name) has the drive letter. Restore points are committed with write-through renames and a flush of the volume, on Windows as on the backup server. Removing it (as on Linux) sets the LUN offline (its drive letter goes), unregisters and disconnects the target's session unless another repository disk uses it, and takes it out of `repository-disks.json`; the data stays on the LUN.

### S3 repositories

A repository can be a folder of a bucket on S3-compatible object storage: AWS S3, a provider on the internet (Hetzner,
IONOS, Wasabi, Backblaze B2 and others) as a second fire compartment, or a service of your own (RustFS, the community
fork of MinIO, Ceph, a NAS's S3 service). It is a full repository: backup jobs write into it, copy jobs copy into and
out of it, and every restore, verify, garbage collection and tape job reads from it directly.

**Encrypt it** when you add it (a key from *Settings → Keys*): then the provider sees only sizes and counts. Without
a key, its data lies at the provider unencrypted and only TLS protects it on the way; the console marks such
repositories. The keys under the bucket's folder are listed in
[repository-format.md](repository-format.md#s3-repositories).

**Add** one under *Infrastructure → Repositories → Add repository → S3-compatible object storage* (Administrator):
- **Endpoint** (https only), **region** (services without regions take any, e.g. `us-east-1`), **bucket** and a
  **folder** in it. The bucket must exist; backdafuckup never creates or deletes a bucket and only touches objects below
  its folder. A folder with other objects is refused.
- **Access key and secret:** the secret is kept encrypted with the server's key ring and never shown again. The keys
  need to list, read, write and delete objects in the folder, and to list and abort multipart uploads. Garbage
  collection aborts uploads older than a day; when the service refuses to list them (403), it notes that in the session
  log and finishes (a lifecycle rule that aborts incomplete multipart uploads does it then); any other failure there is
  a warning, and the next run tries again.
- **Certificate:** trusted by the system's certificate authorities, or (a service with its own certificate) by its
  pinned key. *Test* shows the certificate; *Pin this key* takes it.
- **Bucket in the path** (path-style addressing; most S3-compatible services) and **checksums only where S3 requires
  them** (many S3-compatible services refuse the newer checksums of the AWS SDK; integrity is checked with Content-MD5).
- **Space it may use** (optional): its quota for the free space shown and the metrics; without one the console shows "no
  limit".
- **Repacking** (see below): after how many days a pack may be repacked, and from which share of unused bytes.

**Held by a proxy:** choose a backup proxy under *On* (one whose agent can hold repositories on object storage), e.g. a
proxy in a DMZ with internet access when the backup server has none. The proxy then talks to the bucket: it gets the keys
from the server over its repository connection (TLS) and keeps them in memory only, and keeps the repository's local
cache below its program directory (Linux: `/opt/backdafuckup-proxy/object-stores`; Windows:
`%ProgramData%\backdafuckup-proxy\object-stores`). Copies between a directory on that proxy and its bucket run on the proxy;
from another proxy they go proxy to proxy (see *Backup copy jobs*). *Test* runs from the server; the proxy checks the
bucket again when it creates or opens the repository, and changed settings stay only when the proxy can open it with
them.

*Test* reads the endpoint's certificate and says whether the folder is empty (a repository is created there), holds a
repository (it is added and its restore points are imported, as with a directory), or holds other objects. A repository
that another installation still uses (its lease, renewed every minute, is younger than ten minutes) is refused unless
you take it over on purpose.

**How it works:**
- Same formats as a directory: packs, their index, the restore points' manifests and indexes. The server keeps a local
  cache of the index and the metadata in `<data directory>/object-stores/<id>/` (about the size of the restore points'
  indexes, 32 bytes per 1 MiB of each disk of each restore point); everything in it can be rebuilt from the bucket.
- New chunks are collected in packs of the pack size on the server's disk and uploaded when full; a restore point is
  committed by uploading its manifest after everything it refers to. Whether a chunk is there already is answered from
  the local index, without a request.
- Restores read whole runs of a pack per request, single chunks (file-level restore, instant recovery) one request
  each; over the internet these are slower than from a directory.
- **Verify:** quick checks every pack a restore point needs once, by its size (no download); full downloads what it
  checks (which some providers bill as egress).
- **Garbage collection** deletes packs nothing refers to at once. A pack still partly used is repacked (downloaded,
  written anew, deleted) only from 50 % unused on (settable) and only once it is older than the minimum storage time you
  set: providers that bill a minimum storage time (e.g. 90 days) bill an early delete anyway. At most 64 GiB are copied
  per run.
- **Removing** it from the console keeps the bucket's data; adding the same folder again imports it.

**Settings of providers:**

| Service | Endpoint | Bucket in the path | Checksums only where required | Notes |
|---|---|---|---|---|
| AWS S3 | `https://s3.<region>.amazonaws.com` | off or on | off or on | |
| RustFS, MinIO fork, Ceph RGW | the service's https address | on | on | Own certificate: pin its key. |
| Hetzner, IONOS, Wasabi, Backblaze B2 | the provider's regional endpoint | on | on | Minimum storage time: see the provider (Wasabi 90 days). |

### Scale-out repositories

Several directory repositories on different volumes (**extents**) form one **scale-out repository**. Jobs write to the scale-out repository; it decides on which extent each chain lives.

- **A chain** is one job's restore points of one VM, Kubernetes namespace or cluster scope, together with that VM's SQL Server backups. It lives on one extent: an incremental reuses the chunks of its previous restore point, and chunks are deduplicated only within one extent.
- **New chains** go to the active extent with the most room. Room is its free space minus what running backups reserve (their expected size), minus a share kept free (*Keep free for new chains*, 5 % by default). With less than 2 % between two extents, the one with fewer running backups wins.
- **Restore points keep their ids** wherever they move. Restores, verify, tape jobs and file-level restore read each restore point from the extent it is on.

**Making one.** *Backup Infrastructure → Repositories → ⋮ → Add extent (makes it a scale-out repository)…* (`POST /api/repositories/{id}/extents`):
- The repository becomes the first extent of a new scale-out repository, keeping its name.
- Its jobs write to the scale-out from then on, and its chains stay where they are.
- More extents are added the same way on the scale-out repository.
- **Rules for extents:** every extent of one scale-out uses the same block size. Two extents on the same volume are refused, or free space would count twice.
- **An existing directory:** it is imported as the extent, with its restore points.
- **On a backup proxy:** *On: proxy …* in the dialog (`hostProxyId`) puts the extent on a proxy with the repository role, as a path of that machine (its repository disks are offered to click); the proxy's agent creates or finds the repository there. A repository on a proxy can also become the first extent. Extents on proxies and on this server mix freely (for example one extent per proxy, each on its own SAN LUN):
  - **Room** is what the proxy reports; the balancer asks every minute. "Same volume" on a proxy means the same repository disk (or, outside them, the same drive or root file system of that machine).
  - **Offline** while the proxy is not connected or its repository disk has a problem: no new chains, and chains on it start anew elsewhere (or wait), as for an unreachable directory.
  - **Moves** to and from an extent on a proxy run through this server: it reads the chunks the target lacks from the source and sends them; the target checks each.
  - Maintenance, sealing and evacuating work as for any extent.

**Extent states**

| Extent | New chains | Next backup of a chain on it | Restores |
|---|---|---|---|
| Active | yes | incremental there; with little space too (a rebalance relieves it) | yes |
| Sealed | no | a new full on another extent; the older points stay until retention removes them | yes |
| Evacuating | no | incremental there until the move switches the chain | yes |
| Maintenance | no | a new full on another extent (or the VM is skipped, see below) | no |
| Offline (directory unreachable, or its proxy away) | no | as in maintenance | no |

- **Seal** an extent that should no longer grow (*⋮ → Seal*).
- **Maintenance** closes an extent for work on its volume. Nothing is read or written there until it ends; it closes once the restores, file browsers and backups using it have finished (`PUT /api/repositories/{id}/extent`).
- **Unavailable extent** (maintenance or offline): with *Chain on an extent in maintenance or offline: new full on another extent* switched off, such VMs are skipped with a warning instead.
- **SQL Server log backups** of such a VM go to another extent for that run only.

**Moving chains.** *Repositories → the scale-out → Chains → ⋮ → Move to …* (`POST /api/repositories/{id}/moves`) copies a chain to another extent and then switches it:
1. **Measuring and copying:** first it measures what the target lacks: every chunk of the chain, also those it shares with other chains (dedupe), so a chain whose own new data is small can still need many GB. A move that would leave the target below *Keep free for new chains* is refused with both numbers. Then its restore points are copied oldest first, while backups and restores go on. Only chunks the target does not have yet are read, and they are stored as they are, checked.
2. **SQL Server backups:** they follow one by one.
3. **The switch:** it waits for a running backup of that chain (*Wait for its backup*, 6 hours), copies what that backup wrote, and switches the restore points to the target in one step. Every next backup of the chain is an incremental on the target.
4. **Deleting the source copies:** only once nobody reads them any more. A file browser or a published database keeps its copy until it is closed.
5. **Garbage collection** then frees the space on the source: about the chain's own new data; chunks other chains share stay.

The session shows one task per chain with its progress. A move that is interrupted (service restart) leaves its copies for the next move of the chain; nothing is lost or counted twice. *Move at most MB/s* keeps moves from slowing backups on the same disks.

**Evacuating** (*⋮ → Evacuate*, `POST /api/repositories/{id}/evacuate`) moves every chain off an extent to the active extents with the most room:
- **Points without a job** (brought back from tape, of deleted jobs) are moved one by one.
- **When it is done,** the extent is empty and sealed, and can be removed (*⋮ → Remove extent*).
- **Removal is refused** while the extent holds anything or is the last extent.
- **On disk:** the directory itself is kept.

**Rebalancing**
- *Rebalance…* shows a plan first: which chains move where, what each takes on its target (measured, shared chunks included) and each extent's free space before and after (the source gets back about the chain's own new data). *Move* runs it.
- **What it changes:** it moves chains from the fullest active extent to the one with the most room, choosing the chain after whose move the fuller of the two is emptiest, and of equal ones the chain that copies least. It stops when the extents are within the limits.
- **Chains it leaves alone:** those that are backing up, were moved recently (*Rest after a move*, 7 days), or are due within the hour.
- **Automatic rebalance** runs in the window (days, from–to, time zone) when an active extent has less than *Low free space* or the extents differ by more than *Imbalance* percentage points of use. *At most GiB per run* caps a run; a run that reaches the end of the window pauses and continues in the next one.

**Limits**
- Deduplication works within an extent, not across extents. VMs that share much data (clones of one template) deduplicate best on one extent.
- Extents are directories for now; SMB and NFS extents come with those repository types, S3 extents later.
- **A lost database:** add each extent's directory as a repository again, then add them as extents of a new scale-out repository. Their restore points are imported with their ids.

## Backup copy jobs

A copy job copies the restore points of backup jobs into another repository: other storage in the same building, a
repository on a backup proxy at another site, or an S3 repository at a provider on the internet. The copies have a
retention of their own; every kind of restore works from them.

**Create** one under *Backup Jobs → Copy jobs → New copy job* (Administrator; running one needs Operator):
- **What:** one or more backup jobs (VMs, computers, Kubernetes namespaces alike), and optionally their SQL Server
  backups (log, full and system database backups), so that point-in-time restores work from the copies too.
- **Where to:** another repository than those the backup jobs write to, with the same chunk size (a copy keeps its
  chunks). A scale-out repository is fine (choose it, not one of its extents): the copies of a VM stay on one extent
  while it can take them.
- **When:** *right after each run* of a backup job (also after a failed one, which may have saved some VMs, and after a
  SQL Server backup run that saved something), at most every 5 minutes (`Engine:CopyMinInterval`), so a burst of runs
  becomes one copy; or *on a schedule*. A copy job with work left (its target was offline, a copy failed) starts again
  every hour (`Engine:CopyCatchUpInterval`).
- **Window** (optional): the days and hours copying may run, e.g. at night over a slow link. Outside it, a copy job
  waits; at its end, a running copy pauses: the restore point being copied is interrupted, and the next start of the
  window continues it without sending again what arrived.
- **Bandwidth** (optional): at most so many MB/s of the session (stored, i.e. compressed bytes).
- **Retention:** the newest N copies of each VM, plus weekly, monthly and yearly ones, by the same rules as backup jobs,
  in the copy job's time zone. Only restore points this retention keeps are copied: a first run of a copy job that keeps
  7 copies of a backup job with 30 points copies the newest 7 (and the weekly, monthly and yearly ones), not all 30.
  A restore point the backup job deletes stays as a copy; one deleted before it could be copied is named in the log.

**What a copy is:** a restore point of its own (a new id) in the target, from the time of the original, that belongs
to no backup job: the backup job's retention, its next incremental base and tape jobs ignore it. It carries no change
tracking of the original, so deleting it never touches the original's. *Backups & Restore* shows the copies of a copy
job as a block of their own, and each copy with the pill *copy*.

**How data travels:**
- Only the chunks the target lacks are sent, as they are stored (compressed), and checked against their hash where they
  arrive. Each copy is verified quickly where its repository is (on its proxy for a repository on a proxy); a copy that
  does not verify is deleted. A restore point that fails three times is left out with a warning.
- **The path is chosen per pair of repositories** and named in the session log ("Copies from … into … go …"):
  - **On the proxy:** when one proxy holds both (two repositories on its disks, e.g. two arrays attached to it), its
    agent copies between them on its machine; only commands and the manifest cross its connection to the server. The
    bandwidth limit holds there too. Agents from before this version cannot; their copies go through the server until
    their next update.
  - **From proxy to proxy:** when the source is on one proxy and the target on another, and the target's proxy has its
    data port open (TCP 9556, as for backups from proxy to proxy; see *Backup proxies*): the source's proxy reads the
    chunks the target lacks and sends them straight to the target's proxy, TLS with the key the server pins. The server
    still writes the indexes and the manifest and has the target verify the copy; the chunks pass neither the server
    nor its network. If the source's proxy cannot reach that port, or the transfer breaks, the log warns, the rest of
    that restore point goes through the server, and for an hour copies between these two proxies go through the server
    at once ("could not reach … at its last try").
  - **Through the backup server:** in every other case. A repository on a proxy at another site is reached over that
    proxy's own connection to the server (HTTPS, opened by the proxy; no port to open at the remote site). The target is
    asked which chunks it has in batches (one round trip per 4096 chunks), so latency counts little. A proxy at another
    site whose data port the source's proxy cannot reach (no route, a firewall) is served this way.
  - Moves between the extents of a scale-out repository choose the same way: two extents on one proxy move on it, two
    on different proxies from proxy to proxy.
- **Interrupted copies and garbage collection:** what an interrupted copy sent is referenced by no restore point yet.
  Automatic garbage collection of the target therefore waits up to 3 days (`Engine:CopyResumeHold`) for interrupted
  copies to be finished, and runs when they are. One started by hand runs and says what it removes.

**SQL Server backups:** a copy job copies the backups the copies' point-in-time window needs: from the oldest of the
newest N copies (plus the full before it), like SQL retention. A point-in-time restore takes each backup from the
original while it exists, else from a copy, so it still works after the backup job has deleted the originals.

**Removing a copy job** keeps its copies; they are listed as copies of a removed copy job until they are deleted.

**API:** `GET/POST /api/copy-jobs`, `PUT/DELETE /api/copy-jobs/{id}`, `POST /api/copy-jobs/{id}/run`; the copies of a
job: `GET /api/restore-points?copyJobId=…`. Runs are sessions of the kind *Backup copy*.

## Backups & Restore

The page lists every VM and Kubernetes namespace with restore points once, with its newest restore point. Expanding one loads all its restore points (Restore, Verify, Delete); its *Restore* button restores from its newest one.

- **Kinds:** each kind of object has an icon and a color, before every name and as a stripe on its job's block: blue for VMs, teal for Kubernetes namespaces. A job's block also names its source (*pool …* or *cluster …*). With more than one kind, a row above the filters shows the counts and filters by kind (`/backups?kind=vm`, `kind=k8s`). *History*, *Home* and the session page mark sessions the same way and say *Namespace backup* or *Namespace restore*.

- **By job** (the default): one block per job, with its schedule and how many of its VMs missed a run, have no restore point, or are crash-consistent with a warning.
  - A VM in two jobs is listed under both, each with its own restore points.
  - VMs that are in a job but have no restore point of it yet (just added, or every run failed for them) are listed with *no restore point*.
  - Restore points of deleted jobs are listed last under *Without job*.
- **By VM** (*By VM or namespace* once there are namespaces): one row per VM or namespace with all its jobs.
- **Missed a run:** a VM's newest restore point in a job is older than the job's most recent scheduled start that is at least 12 hours ago (a job with hundreds of VMs runs for hours). Jobs without a schedule and disabled jobs never mark a VM.
- **Filters:** name (VM or job), jobs, repository, content (Active Directory, SQL Server), consistency of the newest restore point, state (missed a run, no restore point, up to date) and the age of the newest restore point. Sorting by name, oldest restore point first, or size. On a phone only the search is shown; *Filters* opens the rest and shows how many are set.
- **Links:** filters, grouping and sort are in the address, e.g. `/backups?state=stale&state=nopoint` for every VM that needs attention; reload and Back keep them.
- Long lists show 100 VMs per block, then *Show all*.
- **API:** `GET /api/restore-points/vms` returns one row per VM with the same filters (`q`, `jobId`, `repositoryId`, `content`, `consistency`, `state`, `olderThanDays`; see the API reference). The restore points of a VM: `GET /api/restore-points?vmId=…&jobId=…`.

**Retention** (job → *Storage*): *Restore points to keep* keeps the newest N restore points of each VM, namespace or computer; older ones are deleted after each run. Under *Keep longer* the job also keeps, for each of that many recent weeks, months and years, the newest restore point of that period (GFS):
- weeks start on Monday (ISO 8601); weeks, months and years are counted in the time zone of the job's schedule, and the current one counts;
- a period without a restore point (the job did not run, or every run failed) does not use up a slot: 4 weekly points are the newest points of the 4 most recent weeks that have one;
- a restore point can count for several of them (the newest point is usually also this week's, month's and year's); the session log says how many older points stay as weekly, monthly or yearly points;
- every restore point holds all its data (deduplicated), so a kept point never needs its neighbours; space grows only by the blocks that changed between the kept points;
- SQL Server log backups reach back only to the oldest of the newest N points (see *Log backups and point-in-time restore*);
- 0 (the default) keeps no such points; `PUT /api/jobs/{id}` takes `retentionWeekly`, `retentionMonthly` and `retentionYearly`.

JSON responses of the API are compressed (Brotli or gzip) when the client accepts it, except those of `/api/setup`, `/api/auth` and `/api/tokens`, which can carry secrets.

**Entire VM to the original location:**
- The VM gets the MAC addresses of the backup, so the guest keeps its network adapters and their settings (static addresses, DNS servers, DHCP reservations). New MAC addresses are an option only for another location.
- **With *Replace the existing VM*:**
  - the original is shut down and renamed `<name> (replaced <time>)`, and kept unless *Delete the replaced VM* is chosen;
  - it keeps the same MAC addresses, so do not start both VMs at the same time;
  - the restored VM gets a new VM id, because the original still holds the old one. Its jobs then back up the restored VM, starting with a full backup; the session log names each job.
- **Restore points from before a replace:** the catalog records which VM replaced which. A later restore to the original location from an older restore point treats the VM in use now as the original (the session log says so), not the renamed one.
- **A running VM with the same name** that is not the original (e.g. one that replaced it by hand) stops a restore to the original location before anything is written: restore to another location, or shut that VM down or rename it first. A halted one only gives a warning.

**Resume with memory** (restore points with the chip *RAM*, step *Mode* of the wizard): instead of booting from its disks, the VM continues where it was at the backup, with its programs, sessions and caches.
- **How it works:**
  - the disks and the memory image are uploaded; the memory image becomes the VM's suspend image (`type suspend`), next to its first disk;
  - the VM is created from the snapshot with memory's own metadata (`import_metadata` with `check_cpu`), so it is *Suspended*;
  - *Resume the VM* calls `VM.resume` (or `VM.resume_on` the chosen host). Without it the VM stays suspended and can be resumed in Xen Orchestra.
- **Only in the pool it was backed up in:** its memory needs the same kind of CPUs, and XAPI checks them at the import.
- **A copy (another location)** resumes **without network connections**: its NICs are removed, since its memory holds the original's addresses and open connections. Add a NIC (e.g. on an isolated network) once it may be connected. At the original location the VM keeps its networks and MAC addresses.
- **Not for domain controllers:** XAPI keeps the snapshot's VM generation id, so a resumed DC would continue its directory from the backup without Windows noticing a restore (USN rollback). Restore points with memory have no guest details (no guest processing), so the product takes a VM as a DC when its agent reports one, or one of its restore points with guest processing shows it as one; then the wizard offers only a cold start and a resume fails at once. Without either (no agent, never backed up with guest processing) it cannot tell: do not resume a DC.
- **Restore points with memory from before this version** do not name the disks of their snapshot with memory and cannot resume; back the VM up again.
- If XAPI does not create the VM suspended, or refuses to remove the NICs of a suspended copy, the restore fails with that message and removes everything it created; restore without memory instead.

## File-level restore

*Backups & Restore → Restore files* opens a restore point in a file browser: volumes and folders on the left, the folder content on the right.

**How it works**
- The server reads the file systems straight from the repository. Nothing is mounted, no VM is started, and the backup is never changed.
- It finds partitions (MBR, GPT) and LVM volume groups, also across several disks.
- **Drive letters and mount points** come from the backup itself: Windows from the registry (`MountedDevices`), Linux from `/etc/fstab`. This also works for restore points taken without the agent.
- **Readable:** NTFS, FAT, ext2/3/4 and XFS, also on linear LVM volumes.
- **Not readable:** BitLocker, LUKS, ReFS, Btrfs, Storage Spaces, dynamic disks and striped or thin LVM volumes. The browser lists them with the reason.
- **Crash-consistent restore points:** the file system journal is not replayed, so the newest changes before the snapshot can be missing. The browser shows a hint.

**Downloads**
- **One file** downloads as it is.
- **Several files or folders** download as one ZIP file.
  - The ZIP uses ZIP64, so files over 4 GiB and more than 65,535 entries work. One ZIP holds at most 1,000,000 files and folders (`FileRestore:MaxZipEntries`).
  - It keeps modification times, Windows attributes (read-only, hidden, system) and Unix permissions.
  - **Not in the ZIP:** symbolic links, junctions, special files and files whose content cannot be read correctly (deduplicated, EFS-encrypted, cloud placeholders). They are listed with the reason in `_backdafuckup-skipped.txt` inside the ZIP.
  - **Changed names:** names that could leave the target folder when extracted get `_` instead: `\`, a leading drive letter such as `C:`, control characters, and names of only dots and spaces. A name that then collides gets ` (2)`.
- **Errors while reading:** if a file cannot be read in the middle of a download (damaged repository), the download breaks off. The browser reports it as failed instead of saving a short file, and the session log names the file.
- **Download links:** the browser first sends the selection and gets a link back. The link works once, for the same user, for 60 seconds (`FileRestore:DownloadLinkLifetime`).

**Restore to a network share**
- Select files or folders, choose *Restore… → Copy to a network share*, and enter the folder as `\\server\share\folder`. Missing folders are created, and the selected items go directly into that folder.
- The account is a *Windows Credential* (`DOMAIN\user`) with write access to the folder.
- The backup server connects over **SMB 445** (SMB 2/3, NTLMv2). The log names the server with its address, e.g. `fs01 (10.0.0.5):445`.
- **Replace existing files** overwrites files of the same name. **Keep existing files** writes the restored file as `RESTORED-<name>` (then `RESTORED-<name> (2)`, …). Folders are merged in both modes.
- **Kept:** content, modification and access times, the creation time of Windows files, and the attributes read-only, hidden, system and archive.
- **Not kept:** permissions, owners, alternate data streams, and Linux permission bits. Hard links become separate copies.
- **Left out and reported:** links and special files, files whose content cannot be read correctly, and Linux names that Windows does not allow (`\ : * ? " < > |`, a trailing dot or space, device names such as `CON`).
- **Safe writes:** every file is written as `.bdfu-restore-<id>.tmp` and renamed when complete. A failed file never leaves half a file behind. If the backup service stops in the middle of a file, the temporary file can remain.
- **Links on the share:** a link or junction in the way is never written through. Windows servers report them; Samba follows its own symbolic links on the server (`follow symlinks`, `wide links`) and shows them as normal folders.
- **Progress and problems:** every restore is a session of type *FileRestore* under *Sessions*, with progress and one line per problem (the first 500).
  - The session ends with *Warning* when something was left out.
  - It stops early when the connection to the share is lost or after 100 errors in a row, for example when the share is full.
  - *Stop* keeps what was restored so far.
- **Limits:** at most 2 file restores run at the same time (`Engine:MaxConcurrentFileRestoreSessions`). A restore uses its own copy of the restore point, so it goes on when the browser closes.
- **DFS namespaces:** a path such as `\\corp.example\dfs\Exchange` is resolved like Windows does it, with DFS referrals over `IPC$`:
  1. a domain controller names the namespace servers;
  2. a namespace server names the share the link points to;
  3. the restore works directly on that share.

  The log shows each step (`DFS: … → \\fs01\exchange`). Use the full DNS name of the domain: short NetBIOS names such as `\\corp\dfs` do not resolve on a Linux backup server. If a file cannot be renamed into place on the target, it is copied to its name instead (not atomic), and the session ends with *Warning*.

**Restore into a Windows VM (guest agent)**
- *Restore… → Back into the VM* writes the files through the backdafuckup agent in the VM of the restore point. The agent must be online and at least the version that reports file restore (it updates itself after a server update).
- **Original location:** the drive letter from the backup plus the original folder, e.g. `C:\Users\x\Documents`. Not available for volumes without a drive letter in the backup.
- **Another folder:** e.g. `D:\Restore`; the selected items go directly into it. Missing folders are created.
- **Permissions:** with *Restore owner and permissions*, owner, group and the explicit access rights (DACL) come from the backup. Inherited entries are taken from the target folder, as when copying in Windows. This is on by default for the original location and off for another folder, where local accounts and inheritance may not fit. The audit list (SACL) is not restored.
- **How it works:** the server plans the items and the agent fetches them over its own HTTPS connection to the server (port 9555, outbound from the VM as for backups).
  - Every file is written as `.bdfu-restore-<id>.tmp` next to its target and replaces the old file only when complete. A read-only, hidden or system file is replaced too.
  - The agent reports the SHA-256 of every written file; the server compares it with what it sent.
  - Files in use in the VM fail one by one and are listed; the rest goes on.
- **Never written:** through links or junctions on the target (the item fails), into the agent's own folder, or outside the chosen location. Only local fixed volumes are accepted, no network or removable drives.
- **Not restored yet:** symbolic links and junctions of the backup, alternate data streams, the sparse flag. Hard links become separate copies.
- **Stop** lets the agent finish the current file. If the agent neither downloads nor reports for 5 minutes (`Agent:TransferSilenceLimit`), the restore fails; what was written stays. During the restore the agent does not update itself.

**Restore into a Linux VM (SSH)**
- *Restore… → Back into the VM (SSH)* connects to the VM over SSH (port 22) with a *Linux credential* (Credentials → Linux): `root`, or an account that may use `sudo`. Enter the sudo password in the credential if sudo asks for one; sudo with `requiretty` works too.
- **Address:** empty uses the IP addresses the guest tools report; otherwise enter the address and port.
- **Original location:** the mount point from the backup's `/etc/fstab` plus the original folder, e.g. `/home/alice/docs`. Not available for volumes without an fstab entry. **Another folder:** e.g. `/srv/restore`; the selected items go directly into it.
- **How it works:**
  1. The files are uploaded over SFTP into `/var/tmp/bdfu-<id>` (mode 0700, owned by the login account). The selection must fit there; the free space is checked first.
  2. One restore script runs as root (directly or through `sudo`). It puts every file into place as a temporary file next to its target and renames it when complete. It sets mode, times and, with *Restore owner and group*, owner and group (otherwise those of the restore folder), applies the SELinux label where SELinux is on, and creates symbolic links last.
  3. The staging folder is removed at the end.
- **Never written:** through a symbolic link on the target (the item fails), or outside the chosen location. File names never become shell code: they travel base64-encoded and reach commands only as quoted arguments.
- **Host keys:** the first connection trusts the VM's SSH host key; later connections must present the same key or fail with both fingerprints. After a reinstall, remove the old key under *Credentials → Known SSH hosts*.
- **Not restored:** ACLs, extended attributes and file capabilities; hard links become separate copies.

**Audit trail:** every opened browser is a session of type *FileBrowse* under *Sessions*. Its log shows who opened which restore point, every download (files, folders and size, plus skipped items) and every restore started from it. *Stop* in the session closes the browser.

**Limits and resources**
- **Closing:** a browser closes after 30 minutes without use (`FileRestore:IdleTimeout`) and when the service restarts. At most 4 browsers are open at the same time (`FileRestore:MaxMounts`).
- **Retention:** while a browser is open, its restore point is not deleted. Retention removes it at the next job run.
- **Repositories:** a repository cannot be removed while a browser on it is open.
- **Memory:** the browsers share a cache of 512 MiB (`FileRestore:CacheBytes`).

## SQL Server databases

*Backups & Restore → SQL databases* opens the SQL browser for a restore point of a Windows VM backed up with guest processing. It lists the instances (from the backup's registry), their databases with files, sizes and consistency, and the reasons a database cannot be restored. The databases come from the SQL Server writer's metadata. Its plain file lists are told apart by the first page of each file: file id 1 is the primary data file, 2 the log file, higher ids go by the extension.

**Five ways to get a database back**
- **Export files:** a ZIP with the database's files straight from the backup (primary data file first) and an attach script. No agent is involved.
- **Export .bak:** a native SQL Server backup of the database as it is in the restore point, for restoring it anywhere with `RESTORE DATABASE`.
  1. The database is published on an instance in a VM with the agent (the staging instance; the original VM works too). It keeps its name if that is free there, else it becomes `<name>_bdfu_export`.
  2. It is backed up with `BACKUP DATABASE … WITH COPY_ONLY, CHECKSUM` (and `COMPRESSION`, except on Express) into the instance's backup folder or a chosen folder, and checked with `RESTORE VERIFYONLY … WITH CHECKSUM`.
  3. It is unpublished again, also when the backup fails.

  The file is named `<database>_<restore point time>.bak` and never replaces an existing file (`_2`, `_3`, …). SQL Server's service writes it, so a chosen folder must be writable for the service (the backup folder is).
  - *Also keep it on the backup server for download:* the agent then sends the file to the backup server. The session page offers it for 24 hours (`<data directory>\sql-exports`).
  - What the .bak shows: a copy-only full backup taken on the staging instance (its version: a newer instance upgrades the database, and the .bak then restores only there or on newer versions). TRUSTWORTHY is off, and the attaching account is the owner. The staging instance's `msdb` keeps a backup history row.
  - SQL Server stores the name and the file paths the database has at backup time. Inside the .bak the database has the staging name (`<name>_bdfu_export` if its name was taken), and its files have the paths of the temporary publish (`C:\Program Files\backdafuckup Agent\publish\…`). Give the name and new paths when you restore it: `RESTORE DATABASE [shop] FROM DISK = N'…' WITH MOVE N'shop' TO N'D:\SQL\shop.mdf', MOVE N'shop_log' TO N'L:\Log\shop_log.ldf'` (`RESTORE FILELISTONLY` lists the logical names), or in SSMS on the *Files* page with *Relocate all files to folder*. The backup set is named after the original database.
- **Publish:** the agent in a target VM mounts the backup's volumes over a local iSCSI connection (nothing is copied) and attaches the database. Writes go to a temporary overlay in the VM. *Unpublish* (stopping the session), or the chosen time running out, removes the database, the mounts and the overlay. The agent does no other restore work while it publishes.
- **Restore as a new database:** the agent writes the files under the new database's name into the chosen folders, checks each one against the backup (SHA-256) and attaches them. Existing files are never replaced: if a file exists, the restore stops and deletes what it wrote.
- **Overwrite the original database:**
  1. The files are written beside the database's own (`*.bdfu-new`) and checked.
  2. The database goes offline (`SET OFFLINE WITH ROLLBACK IMMEDIATE`: open connections are dropped and their transactions rolled back).
  3. Its files are moved aside (`*.bdfu-replaced`), the restored ones are put in their place, and it goes online again.
  4. The previous files are deleted afterwards, unless *Keep the previous files* is chosen.

  The database itself is never dropped: owner, users, TRUSTWORTHY and Service Broker stay as they are. If it does not come online with the restored files, it gets its own files back and goes online again. Everything written since the restore point is lost.

**Rules and limits of overwrite**
- Only the original database: the same VM, instance and name the backup was taken of. SQL Server takes any database's files when it goes online, so nothing else is offered.
- The database must have exactly the files the backup has. If files were added, removed or moved since, restore it as a new database instead.
- The account must be `sysadmin`. The restored files need the database's space once more until the previous ones are deleted.
- Not possible for system databases, database snapshots (or databases that have snapshots), mirrored or replicated databases, availability groups, and databases with FILESTREAM or full-text files.
- If the agent is interrupted during the swap (crash, service or VM restart), it puts the database's own files back when it starts again, from its journal. The server notices the restart, asks the agent how that ended, brings the database online again with the session's account and deletes the restored copies; the session fails with "nothing was overwritten". If the database was already online with the restored files, the overwrite stands and the session ends with a warning.

**Interruptions** (all ways of getting a database back)
- **Agent restart** (service restart, crash, VM reboot): the agent sends a new run id with its next poll, and the server ends what that agent was doing at once instead of waiting for a timeout:
  - while files are written: the files written so far are deleted once the agent is back (up to 20 minutes, `SqlRestore:LeftoverWaitLimit`); a file the agent finished without reporting it is deleted only if its content is the restored file's. If the agent does not come back, the session lists the files. A partly written temporary file (`.bdfu-restore-*.tmp`, also from a file restore) is deleted by the agent when it starts again.
  - during the attach: the server checks whether the database is attached with the restored files; if not, it deletes them.
  - during a publish or an export: the agent removes the mounts and the iSCSI session from its journal when it starts; the server then removes a database left attached with the session's account.
  - a database a publish left attached after its session had ended (for example the server was restarted while the agent could not drop it): the agent reports it with each poll, and the server removes it with the account of that session and notes it in the session's log (tried again every 10 minutes). A publish whose session no longer exists is named in the server log; remove that database in SQL Server.
- **Server restart:** publishes and exports end, and the agent removes what it set up when it gets 404. A restore session fails with a summary that names the files it was writing and what to check (whether the database is attached or online). The agent finishes or rolls back an overwrite on its own. For a restore as a new database, the server checks the target once its agent is reachable (from 5 minutes after the start, for up to a day, `SqlRestore:CleanupStartDelay` / `CleanupGiveUpAfter`): if the database is attached with the restored files, the session becomes a warning (only the session was interrupted); otherwise the files the restore wrote are deleted, except any a database uses. The session's log says what happened.
- **Stop:** an attach, an overwrite or the backup of an export cannot be stopped halfway. A stop during one of them lets it finish; the session then shows the real result and says so in the log.
- An account that a job or a running session uses cannot be deleted under *Credentials*; the message names the jobs. A job with the SQL Server snapshot but no account (from before this check) falls back to VSS with a warning.

**Accounts**
- A Windows account (the agent logs on with it in the guest; `.\name` for local accounts works) or a SQL Server login, stored under *Credentials*. The agent never stores the account.
- Publish and restore as a new database need `dbcreator` or `sysadmin`; overwrite and export .bak need `sysadmin`.
- With `dbcreator` only, the account attaches the database but cannot open it afterwards: SQL Server makes it the owner, but the database's `dbo` user keeps the original owner (e.g. `sa`), and a login without access cannot take ownership either. Sysadmins (and the original owner) can open it. The dialog and the session log say so; the log names the `ALTER AUTHORIZATION ON DATABASE::[name] TO [account]` a sysadmin runs to give it to the account. The users in the database without a login are then not listed (they can only be read inside it).

**What an attach changes** (publish, restore as a new database): the attaching account becomes the owner, TRUSTWORTHY is off, Service Broker is off. Database users whose login does not exist on the target instance are listed in the session log, with the `ALTER USER … WITH LOGIN` to fix them. SQL Server sets the files' permissions itself (its service, Administrators).

**Not yet:** restore of system databases (restore them with the VM, or from their `.bak`), In-Memory OLTP and FILESTREAM databases.

### Log backups and point-in-time restore

A job backs up the transaction logs of the SQL Server databases in its VMs when *SQL Server backups* is on in its guest processing settings. The backup server runs the backups: at each due time it sends the agent a job with the job's account. The agent runs `BACKUP LOG` (or `BACKUP DATABASE`), sends the files to the repository (deduplicated and compressed like disk data) and deletes them in the VM once the server has committed them. No password is stored in the VM.

**Settings** (job → guest processing → *SQL Server backups*)
- *Log backups every* 5, 15, 30 or 60 minutes, or longer (60–1440 minutes). The times are counted from midnight in the job's time zone: every 15 minutes means :00, :15, :30, :45.
- *Full backups:* native full backups (`BACKUP DATABASE … WITH CHECKSUM`, verified with `RESTORE VERIFYONLY`) on a schedule (daily, or weekly with days and a time). By default only for databases that have no other base: SQL Server before 2022, or jobs with VSS instead of the SQL Server snapshot. *Also for databases whose base is the SQL Server snapshot* takes them for all databases.
- *Start a missing or broken log chain with a full backup at once* (default on): a broken chain gets a full in the same run, plus a warning. A database new to the backups gets its full instead of a log backup, as information, not a warning. That covers a new database, a database switched from SIMPLE to FULL, and a restored copy. SQL Server continues the log chain of the backups a copy was restored from, but those belong to another database.
- *System databases:* full backups of `master`, `msdb` and `model` (default daily).
- *Leave out databases*, and the *folder in the VM* for the files until they are sent (default: the instance's backup folder, subfolder `backdafuckup`).
- The account must be `sysadmin` on the instances. It is needed in VSS mode too once SQL Server backups are on.

**What is backed up**
- Databases in FULL or BULK_LOGGED recovery with a log chain get a log backup. The base of the chain is the SQL Server snapshot of the image backup (SQL Server 2022 and later, method *SQL Server snapshot*, backup type *full*), or a native full.
- SIMPLE databases are noted: they can only be restored to the times of their full backups.
- Left out: database snapshots, read-only, offline and restoring databases, and availability group replicas.
- Compression: `COMPRESSION` except on Express, where the repository compresses instead.

**Sessions:** one session per job and day, *SQL Server backups – <job> – <date>*, with one task per VM. Each run adds to it; the session shows the worst result of the day and the summary of the last run. Its page lists the runs (time, state, log and full backups, bytes); a run opens to the lines of each VM, with every database's backup and LSNs. The session log keeps one line per VM and run plus the warnings, and shows the warnings and the last run unless *Show all lines* is chosen. It does not wait for image backups or maintenance, and it has no Stop button. While an image backup suspends SQL Server for its snapshot, a log backup waits (up to 30 minutes, `Agent:SqlSnapshotLockWait`); a suspend also waits for a running log backup.

**The log chain** (page *SQL Server*, chip per database)
- *intact:* a base and an unbroken chain of log backups since then.
- *no full backup:* no base yet. The next run takes a full if *Start … with a full backup at once* is on.
- *broken:* a gap. The reason names it: another tool's log backup (with its time and file), a new fork (a restore over the database), or a log backup the repository no longer has.
- *SIMPLE:* no log backups; restorable to the times of its full backups only. Switched back to FULL, the next run takes a full backup and the chain is *intact* again.
- Warnings in the day session: another tool's full or log backup (named with time and device; copy-only backups do not count), a switch from FULL to SIMPLE (point in time only up to the last log backup), log backups further apart than twice the interval (RPO missed, for example while the server was down; the chain stays intact), the last log backup older than twice the interval, an agent offline or too old at a due run, an agent restart during a run (host and IP; its finished files follow with the next run).
- **Exactly one tool may take log backups.** Turn off the log backups of maintenance plans, Ola Hallengren jobs and other backup products, including log truncation in other image backup products (e.g. a "truncate logs" option in another product's job). Their full backups do no harm, as long as they are copy-only.

**Interruptions:** while the backup server is down, no log backups run; the log grows in the VM, and the chain stays intact (the next run catches up and warns about the RPO). Files whose upload fails stay in the VM (`sql-backups\queue.json` in the agent folder) and are sent first with the next run. A backup interrupted by an agent restart is resolved through `msdb`: a finished one is sent, a partial file is deleted; nothing is reported as backed up that was not.

**Retention:** the point-in-time window of a VM is the window of its newest restore points (the job's *Restore points to keep*; weekly, monthly and yearly points do not stretch it). Kept are native and system fulls back to the oldest of those restore points (plus the newest one before it), and log backups back to the oldest kept base. A weekly, monthly or yearly point keeps the databases as they were in its snapshot. Retention runs once a day per VM; backups in use by a running restore stay until the next run.

**Restore to a point in time** (*SQL Server* → database)
- The timeline shows what the backups cover (green), gaps (with their reason) and the restore points, full and log backups. Choose *latest*, drag the slider, use the jump buttons, or type a time to the second (local time of the browser). The plan below says which base and how many log backups the restore uses, and the time it reaches.
- STOPAT is in SQL Server's local time; the server converts with the time zone SQL Server stores with each backup.
- **Restore as a new database:** the base (the snapshot's files from the restore point, or the native full downloaded into the staging folder), then each log backup, the last one with `STOPAT`, then RECOVERY. Downloads are checked with SHA-256 and deleted after use.
- **Overwrite the original:**
  1. The database is restored under the name `<name>_bdfu_pit` into `*.bdfu-new` beside its own files, then detached.
  2. If the job backs up its logs: the database goes to `SINGLE_USER WITH ROLLBACK IMMEDIATE` and gets a last log backup, so everything up to the swap stays restorable. That backup is sent with the next run.
  3. The existing swap (offline, files exchanged, online), then `MULTI_USER` again.

  The log chain starts anew afterwards; the next run takes a full.
- **Publish:** only when the base is a restore point. The volumes are mounted as in a normal publish, the database is restored from the `.bkm` onto the mounted files and the log backups are applied; everything goes to the overlay and is discarded with *Unpublish*. With a native full as the base, restore it as a new database instead.
- A restore fails before it starts if the time lies in a gap or before the oldest base; the message names the nearest times it can restore to.

**Full backups as .bak:** the database's page lists the native and system database fulls the agent took, newest first, with *Download*. The file comes straight from the repository through a link that works once, for a minute. Restore it anywhere with `RESTORE DATABASE … FROM DISK = N'…' WITH MOVE …`; `RESTORE FILELISTONLY` lists the logical names. System databases (`master`, `msdb`, `model`) are restored this way, by hand (`master` in single-user mode).

**Limits:** no differential backups, no availability groups or failover cluster instances, no resume of a large upload (it starts again), and one SQL backup object per run and instance in the repository (288 per VM and day at 5 minutes).

## Active Directory

For domain controllers backed up with guest processing. AD records each backup, and single objects and group policies come back from a restore point without restoring the VM. The product reads the backup's directory only through Windows' own AD Database Mounting Tool (`dsamain.exe`) and LDAP, and changes the live directory only over LDAP; it never parses or writes a database file itself.

**Backing up a domain controller**
- **Method:** guest processing with **VSS**. With the method *SQL Server snapshot* the directory is only crash-consistent (the snapshot suspends SQL Server only), and the session warns.
- **A consistent copy of the directory first (IFM):**
  - Before the VM snapshot, the agent copies the directory with Windows' own `ntdsutil "activate instance ntds" "ifm" "create full …"`. This takes seconds for a small directory.
  - The copy is `ntds.dit` in clean shutdown state plus the registry hives, in `%ProgramData%\backdafuckup\ad-ifm` (only SYSTEM and Administrators).
  - ntdsutil takes its own shadow copy, so the copy is consistent even when the VSS freeze of the VM snapshot runs out (slow storage, 10 s limit), and AD records it as a backup: `repadmin /showbackup` shows its time, event 1917, no more event 2089.
  - After the VM snapshot the agent deletes the folder; the copy lives on in the restore point. If the agent stops in between, it deletes the folder at its next start.
  - Needs free space for one more copy of `ntds.dit` plus 1 GiB on the system volume, else the backup goes on without it, with a warning.
- **VSS full:** the agent reports the domain role, and a domain controller gets a VSS full backup (`VSS_BT_FULL`), which the NTDS writer records too when the freeze holds. All other VMs stay copy-only.
  - Exception: a domain controller with SQL Server databases in a job with SQL Server log backups stays copy-only, with a warning (SQL Server would record a VSS full as a full backup of every database). Back such a VM up in a job without log backups.
- **The restore point:**
  - It carries an *AD* chip and the facts at backup time: domain, paths of `ntds.dit`, its logs and SYSVOL, invocation id, USN, functional levels, Recycle Bin, tombstone and deleted-object lifetimes.
  - The directory has its own consistency: application-consistent with the IFM copy (also in a crash-consistent restore point), otherwise from the NTDS writer. A crash-consistent directory is a warning; the recovery on the domain controller replays its logs.
  - Restore points from before this version are marked by the server when it starts, from their guest metadata.

**Opening a backup's directory** (*Backups & Restore → Restore → Active Directory objects*)
- **Choose:**
  - a domain controller of the same domain with the agent, online and with the AD DS tools (`dsamain.exe`). Best is the DC the backup is from (listed first and marked): on a DC with a VM generation id, dsamain does not open the backup of another DC that has none (events 2168, 2173, 1001), and the session says so;
  - a domain admin of the domain (member of Domain Admins or Enterprise Admins; under *Credentials*). The explore checks it when it opens and refuses another account (see *The account* below).
- **The database and its logs are copied into a work folder on that DC:**
  - The IFM copy's `ntds.dit` if the restore point has one, else the live `ntds.dit` with `edb.chk` and `edb*.log`, go into `%ProgramData%\backdafuckup\ad\<session>`. Only SYSTEM and Administrators can open the folder.
  - The copy goes through the agent, each file checked with SHA-256.
  - Free space needed: the files plus 10 %, at least 1 GiB more.
- **The copy is served there:**
  - `esentutl /r` recovers the copy.
  - `dsamain` serves it read-only over LDAP on four free ports from 50000 (LDAP, LDAPS, GC, GC-SSL).
  - dsamain listens on all interfaces. It gives data only to Domain Admins and Enterprise Admins; any other account gets the rootDSE and then `operationsError` (1, `000004DC`) on every search. Block 50000–50999 in the Windows Firewall if other machines could reach the DC on them.
- **The DC's Windows version must be the same or newer:** dsamain cannot open a database from a newer Windows (e.g. Windows Server 2025's database on a 2022 DC).
- **The copy holds every password hash of the domain.** It is deleted:
  - when the session is closed (*Close*, or *Stop* on the Sessions page);
  - after 60 minutes without use (`AdExplore:IdleTimeout`; the agent itself after 75);
  - when the backup server restarts (as soon as the DC's agent is reachable);
  - when the agent starts again (from its journal `ad-mounts.json`).

  A folder that cannot be deleted is an error in the agent log with its path: delete it by hand. At most 4 sessions are open at a time (`AdExplore:MaxOpen`).
- **Audit:**
  - The session *AD explore* logs who opened what, the copied files, every object someone viewed and the closing.
  - It stays open when the page is left. The page continues an open session of the same restore point.

**Browsing and comparing**
- **States:** each object of the backup gets its state in the live directory, matched by objectGUID (deleted objects too):
  - *unchanged*;
  - *changed*;
  - *deleted* (in Deleted Objects: with the Recycle Bin with all attributes, without it a tombstone);
  - *recycled* (Recycle Bin, past the deleted-object lifetime);
  - *gone* (removed after the tombstone lifetime).
- **What counts as a change:**
  - Attributes the DCs maintain themselves (logons, USNs, replication data) do not.
  - Links (e.g. `manager`, `member`) are compared by the objectGUID they point to.
  - A move shows as a different parent (`parentGUID`); renaming an OU changes nothing below it.
- **The search** goes page by page through the backup. By default it shows what was deleted or is gone since the backup; *Search further* continues.
- **The object view** shows every attribute in the backup and live, the differences, the group memberships, and for each attribute whether a restore can write it and why not.

**Restoring objects**
- **How:**
  1. Choose objects (or attributes in the object view).
  2. The preview lists every write with its DN and old and new values; nothing is written yet.
  3. Type the live domain to confirm.

  The restore runs as the session *AD restore*, with one task per object and every write in its log.
- **Deleted, Recycle Bin on:** reanimated with its objectGUID and SID; attributes, links and the password come back with it.
- **Deleted without Recycle Bin (tombstone), or recycled:**
  1. Reanimated with its objectGUID and SID.
  2. The attributes the tombstone lost are written from the backup.
  3. It is added back to its groups.
  4. Accounts: with a password entered in the dialog, the password is set and the account enabled as in the backup. Otherwise it stays disabled and must change the password at the next logon.
- **Gone:** with *Re-create objects that are gone*, created anew from the backup, with its attributes and memberships.
  - It has a **new objectGUID and SID**: permissions on other objects, SID-based assignments and references from other domains do not follow (the preview and the log say so).
  - Accounts as above. A re-created computer must join the domain again.
- **Changed:**
  - The chosen attributes are written back. Links are mapped to the live objects by GUID; a value whose object does not exist live is skipped with a warning.
  - *Move moved objects back* moves and renames an object into its old place.
- **Order:**
  - Parents come first, and links can point to objects restored in the same run.
  - An object whose container is not live (and not restored with it) is skipped, or goes into the container given in the dialog.
- **Passwords:** entered in the dialog only. They travel in memory and in the agent's job, are written as `unicodePwd` over a signed and sealed LDAP connection, and are never stored or logged.
- **Never:**
  - no live object is deleted;
  - no passwords or SID history from the backup;
  - no security descriptors of objects (except those of group policies);
  - no links with binary data (e.g. `msDS-KeyCredentialLink`);
  - nothing in the configuration partition (sites), in DNS zones or in other domains of the forest.
- **The account:** a member of Domain Admins (or Enterprise Admins).
  - dsamain serves the backup's directory only to them. The agent does not start it with `/allowNonAdminAccess`: that would let every account of the domain that reaches the port read the backup while the explore is open.
  - A delegated account would also not see the tombstones: only Administrators may list `CN=Deleted Objects`, so a deleted object would look *gone* to it.
  - A restore writes as this account, so the domain's own permissions and auditing apply ("Reanimate Tombstones", write and create the objects, reset passwords, write SYSVOL); domain admins have all of these.

**Restoring group policies** (tab *Group policies*)
1. A staging folder `<SYSVOL>\<domain>\Policies\{GUID}.bdfu-new` is created in the DC's SYSVOL, with SYSVOL's permissions.
2. The backup's files of the policy (`SYSVOL\domain\Policies\{GUID}` in the restore point) are copied into it with their permissions, each checked with SHA-256.
3. The folders are swapped. The current one stays as `{GUID}.bdfu-replaced` until the restore is done, and comes back if it fails.
4. The container (GPC) is restored like an object. A gone policy is re-created under the same `{GUID}`, with its `User` and `Machine` containers.
5. The version goes up in `GPT.INI` and `versionNumber`: user and computer half each to max(live, backup) + 1. Clients then apply the policy again, and DFS-R replicates it.
6. The DACL comes from the backup.
7. With *Add the links back*, the links the backup had on the domain and the OUs are added where they are missing (not on sites).

An interrupted restore is cleaned up when the agent starts:
- a staging folder is deleted;
- a set-aside folder goes back if the policy has no folder, otherwise it stays and the agent log names it.

Only folders named `{GUID}` or `{GUID}.bdfu-*` directly in `Policies` are ever touched. WMI filters are not restored.

**Restoring a whole domain controller** (VM restore)
- **New VM generation id:** XCP-ng gives a restored VM a new VM generation id. At the first start, Windows Server 2012 and later then restore AD non-authoritatively: a new invocation id, the RID pool dropped, and the newer changes taken from the other DCs.
  - The restore session logs the old and the new id.
  - If the id is missing or unchanged, it warns: start the VM without network and handle it by hand (USN rollback risk).
  - **Only a VM with a generation id gets a new one.** A VM created from a template without one has an empty `generation_id` (`xe vm-param-get uuid=<vm> param-name=generation_id`), which XAPI never fills in later, and its restored copies get none either. On such a DC `msDS-GenerationId` of its computer object stays empty. Every backup of such a DC ends with a warning, and the restore wizard and session warn. Create domain controllers from a template with a VM generation id (XCP-ng's Windows templates have one).
- **A copy beside the original:** a copy at another location has the same name, addresses and computer account as the original. Connect it only to an isolated network; the wizard and the session warn when it is powered on.
- **Not done by the product:**
  - Recovering a whole forest follows Microsoft's *AD Forest Recovery* guide.

### Authoritative restore

Spec: [`2026-12-22-1044-ad-authoritative-restore`](../agent-os/specs/2026-12-22-1044-ad-authoritative-restore/shape.md), with the lab spikes.

LDAP cannot write a password from a backup, so the agent exchanges the DC's own database for the restore point's IFM copy, without a VM restore or a reboot:

- **Checks** (`AdAuthoritativeChecks`): read-only, run for the dialog and again right before the exchange; the server adds the kind of copy and other work on the DC. A refused check has no override. Changes that only this DC has are found by comparing the partners' `msDS-NCReplCursors` with the local objects' `uSNChanged` and replication metadata.
- **Exchange** (`AdAuthoritative`, Windows calls in `WindowsAdDatabase`): a fresh copy goes to `bdfu-restore` next to the database. NTDS stops, the registry value `Database restored from backup` is set *first* (NTDS then takes a new invocation ID, whichever database it starts with), logs move to `bdfu-previous`, `File.Replace` swaps `ntds.dit`, `ntdsutil` marks the objects by `<GUID=…>`, NTDS starts.
- **ntdsutil** exits with 0 even when it found nothing, and its output is localized. What counts is the list of objects it writes and, later, the objects on a partner. It adds 100,000 to the backup's version numbers; `verinc` is raised when a live version is higher.
- **Way back**: every step is in the journal `ad-authoritative.json` before it happens. Until NTDS has run with the backup's database, a failure or a restart of the agent or the computer puts the old one back; after that the agent only finishes. The old database is deleted once replication works.
- **Result**: DNS on the DC is away for a moment, so the result is kept in `ad-authoritative-result.json` and sent until the server has it. The server does not end this job when the agent restarts.
- **Memberships** of users that were only removed from a group do not come back with ntdsutil; the agent adds them on a partner DC.

## VMware vSphere

backdafuckup backs up VMs of a vCenter Server and restores them, with only public vSphere interfaces: the vSphere Web Services API (vim25), changed block tracking (CBT), HotAdd and VMware Tools. It needs no VDDK and no VMware software on the backup server. Disks are read and written by a **backup proxy**: a small Linux VM in the vCenter to which each disk is hot-added.

### Requirements

| Item | Notes |
|---|---|
| vCenter Server | 7.0 or later (tested with 7.0.3). A standalone ESXi host is refused: snapshots, CBT and HotAdd need vCenter. The license must allow the vSphere API (not the free ESXi). |
| vCenter account | An SSO user (e.g. `backup@vsphere.local`) with the privileges in [vCenter account](#vcenter-account). |
| Backup proxy | At least one Linux VM (x64, any distribution with systemd) in the vCenter, see [Backup proxies](#backup-proxies). |
| VMs | Hardware version 7 or later (for CBT). VMware Tools for guest processing without the agent, for the agent installation through the Tools and for guest addresses. |

### Network ports

| From → to | Port | Used for |
|---|---|---|
| Backup server → vCenter | TCP 443 (HTTPS) | vSphere API |
| Backup server → ESXi hosts | TCP 443 (HTTPS) | Only for installing the agent through VMware Tools (file copy into the guest) |
| Backup proxy → backup server | TCP 9555 (HTTPS, WebSockets) | The proxy's control connection and the disk data (NBD inside WebSockets). Outbound from the proxy only. |
| ESXi hosts (VMkernel addresses) → backup server | TCP and UDP 111, TCP 2049, TCP and UDP 20048 | Instant VM recovery: the NFS datastore a recovered VM runs from. Only when the NFS server is turned on, see [The NFS server for instant recovery](#the-nfs-server-for-instant-recovery). |

### Add a vCenter

*Sources → Virtualization → Add pool or vCenter*, choose *VMware vCenter*. Enter the vCenter's address, check its certificate and trust it. The ESXi hosts' certificates are taken from vCenter (they are only used for file copies into guests). Then the SSO user and password.

### Backup proxies

A proxy reads the disks of the VMs' snapshots and writes the disks of restored VMs. The server attaches each disk to the proxy VM (`ReconfigVM_Task`, mode *independent non-persistent*, never with a file operation), the proxy finds it by its serial number and serves it to the server through its own connection. Nothing of the VM's disk is copied onto the proxy.

The proxy VM:
- Linux x64 with systemd, 2 vCPUs and 2–4 GB RAM are enough;
- advanced setting `disk.EnableUUID = TRUE` (the disks' serial numbers must be visible to the guest);
- a paravirtual SCSI controller with free places for hot-added disks, ideally a second one (bus 1) besides the system disk's;
- it must see the datastores of the VMs it serves: a proxy on each host with local datastores, one per cluster for shared datastores;
- it reaches the backup server on port 9555.

Install it under *Backup Infrastructure → Backup Proxies → Add proxy* (Linux; for a Windows server see *Windows proxy* below). The console shows one line to run as root on the proxy machine:

```
curl -sSL --pinnedpubkey 'sha256//…' --insecure -H 'Authorization: Bearer bdfupi_…' https://backup01.corp.example:9555/api/agent/proxies/<id>/install.sh | sudo bash
```

It downloads the agent (one file; its SHA-256 is checked), installs it as `/opt/backdafuckup-proxy/backdafuckup-proxy` with its systemd unit, enrolls it with the one-time install token (valid 24 hours, spent by the enrollment) and starts it; the proxy shows as online within seconds. Run again with a new token, it replaces an installation. A spent, wrong or expired token is refused with the reason ("backdafuckup proxy install: …") and exit code 1. The same installer can be downloaded as a script (*download the same script*, then `sudo bash install-backdafuckup-proxy.sh`). The token travels in a header, not in the URL. With the server's own self-signed certificate, curl pins its key (`--pinnedpubkey`, which curl checks even with `--insecure`; that only skips the chain to a CA); with a certificate from a CA the line has neither. *Install by hand instead* in the same dialog shows the previous steps (download, `enroll`, `systemctl enable --now`).

**Updates:** after a server update, a proxy whose agent differs from the server's package is offered the new build as soon as it connects with no disk open. It downloads the file with its key (the server's certificate pinned as at the enrollment), checks size and SHA-256, swaps it into `/opt/backdafuckup-proxy/` and restarts through systemd. A changed systemd unit is not installed this way: copy it when the release notes say so, then `systemctl daemon-reload && systemctl restart backdafuckup-proxy`. Agents without the self-update, and units without `ReadWritePaths=/opt/backdafuckup-proxy`, are updated once by hand.

**Addresses and restart:** the agent reads its addresses and network interfaces afresh for each hello, and the server asks every connected proxy for them once a minute (message `network`, `ProxyAgents.WatchNetworkAsync`); a change is logged ("its addresses changed") and counts for proxy and address choice, the console and the data path view without a restart. An agent older than this keeps the addresses of its hello until its self-update. *Restart agent* in the console (`POST /api/proxies/{id}/restart`, message `restart`) ends an agent installed as a service with the update's exit code, so systemd or the Windows service recovery starts it again; it is refused while sessions have disks open on the proxy, a repository on it is in use or a tape drive on it is busy. Guest agents restart the same way (`POST /api/agents/{id}/restart`, command `Restart`, answered before the agent ends), refused while they back up, restore, publish or run a SQL Server or Active Directory job.

A job uses a connected proxy whose VM is powered on, has a free SCSI place and sees all datastores of the VM: the proxy that holds the job's repository first (it then backs the disks up itself, see *Repositories on backup proxies*), then one on the VM's host, then one in its cluster, then the one with the fewest disks attached. The session log names the proxy and why others were not used.

**Backup proxies of a job** (*Jobs → job → Advanced → Backup proxies*): *Automatic* (none chosen) as above, or a fixed list: only those proxies read the job's disks by HotAdd, in the same order of preference; if none of them can, the VM fails with the reason. The proxy that holds the job's repository reads XCP-ng disks over NBD only if the list includes it. Backups from storage snapshots choose their SAN proxy automatically (one array snapshot serves the VMs of several jobs), the proxy holding the repository first.

**Only when named** (*Backup Infrastructure → Proxies → hand icon*, `PUT /api/proxies/{id}/automatic`): automatic selection leaves the proxy out, for backups and restores alike. Use it for a proxy that should serve only certain jobs (a production machine, a proxy being brought in):
- It reads sources (HotAdd, NBD, storage snapshots) and moves data only for jobs that name it in their proxy list. A storage snapshot shared by several jobs may use it as soon as one of them names it.
- Repositories and tape it holds are served as before. Disks for a repository on it are written through this server or from another proxy, unless the job names it.
- The proxy list shows it as *only when named*.

### Windows proxy (physical servers with SAN access)

A physical Windows server that already reaches the arrays over iSCSI can read array snapshots for *Backup from storage snapshots*, for instance a backup proxy of another product. It does no HotAdd and no restores.

**Requirements:**
- Windows Server 2019 or later, x64, with curl.exe (part of Windows since 2019).
- Its iSCSI sessions to the arrays connected, as for the arrays' other LUNs (with MPIO).
- Its host object on each array, listing its initiator name. The snapshots are presented to this host object; the agent never changes it.
- It reaches this server on port 9555.

**Install:** choose *Windows* under *Add proxy*. The console shows one line to run in a PowerShell started as administrator:

```
$s = curl.exe -sSL --pinnedpubkey 'sha256//…' --insecure -H 'Authorization: Bearer bdfupi_…' 'https://backup01.corp.example:9555/api/agent/proxies/<id>/install.ps1'; if ($LASTEXITCODE -ne 0) { throw … }; iex ($s -join "`n")
```

curl.exe checks the server's key with `--pinnedpubkey` even with `--insecure` (Schannel, checked on Windows Server 2022). The script:
1. downloads `backdafuckup-proxy.exe` and checks its SHA-256;
2. runs `backdafuckup-proxy.exe install`, which copies the program to `%ProgramFiles%\backdafuckup Proxy`, enrolls (spending the token), keeps the key in `%ProgramData%\backdafuckup-proxy` (SYSTEM and Administrators only), and creates and starts the service `backdafuckup-proxy` (delayed start, restart on failure).

Run again, it replaces the installation. The same script can be downloaded as `install-backdafuckup-proxy.ps1`. `backdafuckup-proxy.exe uninstall` removes the service, the key, the log and the program.

**What it changes on the server:**
- **iSCSI and MPIO:** nothing. It uses the existing sessions; a LUN presented to the host object appears after a rescan (`Update-HostStorageCache`). It never logs in or out. Without a session to the array's target it says so, and the VM is read from its VM snapshot as usual.
- **SAN policy:** if it would bring new SAN disks online (`OnlineAll`, `OfflineInternal`), the agent sets `OfflineShared`, as backup proxies need, and logs it. With `"prepareSan": false` in `agent.json` it only reports it.
- **Disks:** it finds each snapshot disk by its WWN (VPD page 0x83, never by disk number), sets it offline and read-only, and reads it without the cache. Nothing is ever opened for writing.

**Updates:** as on Linux, but the agent stops with exit code 3 after the swap, and the service's recovery starts the new program.

**Its log:** `%ProgramData%\backdafuckup-proxy\proxy.log`.

### Backups

- **Snapshot:** a VM snapshot without memory (`backdafuckup temporary snapshot`), removed after the disks are read. User snapshots are never touched.
- **CBT:** switched on by the first backup of a VM (a quick reconfiguration, also while it runs). The first backup reads only the allocated areas, later ones only the blocks changed since the previous backup. A reset of CBT (e.g. after a Storage vMotion of some versions, or by the quick rollback) makes the next backup read the allocated areas again, with a warning that names the reason.
- **Disks left out, with a warning:** independent disks, raw device mappings and multi-writer disks (vSphere does not snapshot them). Snapshots with memory are not offered for vSphere VMs.
- **Guest processing:** with the backdafuckup agent in a Windows VM, as for XCP-ng (VSS, SQL Server, Active Directory). Without the agent, VMware Tools quiesce the snapshot: VSS in Windows (application-consistent), frozen file systems in Linux (file-system-consistent only, with a warning). If the Tools cannot quiesce, the snapshot is taken again without quiescing, with a warning.
- **Agent installation:** a missing agent is installed with the job's Windows credentials over SMB, or, when the VM has no address the server reaches on port 445, **through VMware Tools** (guest operations): the files are copied through the VM's ESXi host and the service is created with `sc.exe`. With User Account Control on, use the built-in Administrator account or a domain account in the local Administrators group. Agents are matched to vSphere VMs by the BIOS UUID they report.
- **After a crash** of the server, leftover backup snapshots and disks still attached to a proxy are removed by the cleanup (they are recorded before they are created).

### Restore

*Backups & Restore → restore point → Restore entire VM*:

- **To a new location:** the disks are created as new thin disks in a folder named after the VM on the chosen datastores, written through a proxy (only their data), and the VM is created from the backed-up configuration: CPUs, memory, firmware and secure boot, hardware version, disk controllers, disks, NICs. Choose the VM folder and resource pool (by default those of the original VM). The copy gets a new BIOS UUID and, by default, new MAC addresses. While the original VM exists, the copy's NICs start **disconnected**, because the guest comes up with the original's addresses and host name; connect them in vCenter when that is sorted out.
- **To the original location:** the original VM is shut down and renamed `… (replaced <time>)` (or deleted after the restore, if chosen), and the restored VM takes its name, BIOS UUID, MAC addresses and PCI slots, so the guest keeps its network configuration. Its jobs then back up the restored VM, starting with a full backup.
- **Quick rollback** (original location, VM still there): only the blocks changed since the restore point are written back into the existing VM. The VM is shut down, a safety snapshot taken, CBT lists the changed blocks of each disk, and exactly these are written from the restore point; then the safety snapshot is removed (or kept, if chosen) and CBT is reset, so the next backup reads the disks fully. If anything fails, the VM goes back to the safety snapshot. It needs the same disks (same size) and CBT on since the restore point; it is meant for changes inside the guest (a failed update, ransomware), not for damaged storage. **Not for domain controllers:** a rolled-back DC would keep its VM generation id and Active Directory would not notice that it went back in time (USN rollback); restore it fully instead, the restored VM gets a new generation id.

Not restored: vSphere tags and custom attributes, storage policies, the NVRAM (UEFI boot entries; Windows and Linux boot through their fallback boot loader), a virtual TPM's contents, CD-ROM, USB and serial devices. Disks get new UUIDs: an `/etc/fstab` that names a disk by `/dev/disk/by-id/scsi-36000c29…` must be adjusted (by file system UUID, the usual way, works).

### Instant VM recovery

*Instant Recovery* runs a vSphere or XCP-ng VM, or a physical computer as a VM ([Computers](#computers-physical-machines)), straight from a restore point, within minutes and before anything is copied. A VM runs on the platform it was backed up from; a computer on either. Start it from *Backups & Restore → restore point → Restore entire VM → Instant recovery*, or under *Instant Recovery*; the page also lists the running ones with *Migrate* and *Stop*. What differs on XCP-ng is in [Instant recovery on XCP-ng](#instant-recovery-on-xcp-ng).

- **How it runs:** the backup server serves the restore point's disks over NFS 3 as a datastore `bdfu-ir-<id>` (export `/bdfu/<id>`), which one ESXi host mounts from this server. Only that host's VMkernel addresses may mount it. The VM `<name> (instant)` is created around these files from the backed-up configuration, in the chosen folder and resource pool, with new MAC addresses and its NICs **disconnected** by default (the original may still run with the same addresses), and powered on.
- **Reads and writes:** the VM reads its disks from the repository, through a memory cache (`InstantRecovery:CacheBytes`). What it writes goes into an *overlay* on the backup server (`InstantRecovery:OverlayDirectory`); the backup is never changed. The restore points an instant recovery runs from are kept by retention and deletes until it ends.
- **How fast:** measured on vSphere 7.0.3 with the server on Windows: the VM is powered on a second after the mount; a Windows VM had VMware Tools running 24 s later, an Ubuntu VM was up within two minutes.

**Before the first one:**
1. Turn on the NFS server and let the hosts' VMkernel addresses through the firewall: [The NFS server for instant recovery](#the-nfs-server-for-instant-recovery).
2. Give the vCenter account the instant recovery privileges in [vCenter account](#vcenter-account).
3. Plan room for the overlay: what the VMs write until they are migrated or stopped, plus their swap file when the host has no swap datastore of its own (it stays sparse).

When you choose the host, the start form checks it: its VMkernel addresses, how many NFS datastores it mounts against its `NFS.MaxVolumes`, and the address of this server it will mount from. A host that is disconnected, in maintenance mode or at its NFS limit cannot be chosen.

**Then, one of:**
- **Migrate** moves the VMs to production storage by Storage vMotion while they run: a datastore of the vCenter, thin (default) or thick disks, optionally another host. A 40 GiB Windows VM moved in about a minute while it was writing. Afterwards the datastore is unmounted and the overlay deleted; the VM is an ordinary VM (add it to a backup job). A failed migration leaves the VMs running from the backup server and says why.
- **Stop** powers the VMs off, removes them from vCenter (unregister: no file is deleted anywhere), unmounts the datastore and deletes the overlay. **What the VMs wrote is lost.** It is refused while a VM has a disk on another datastore (added by hand); migrate it instead. Stopping the session under *History* is the same as Stop.
- A VM that is migrated or deleted in vCenter by hand is noticed within seconds (`InstantRecovery:WatchInterval`); once none is left on the datastore, the instant recovery ends.

**While it runs:**
- **Restarts of the backup service:** the VMs' disk I/O waits until the service is back, then the instant recovery resumes by itself with the same file handles and the guests carry on (a clean restart on Windows took 35 s). Guests tolerate pauses up to their disk timeout (VMware Tools set 180 s). Update the server only after migrating.
- **Age:** an instant recovery is meant to be migrated or stopped soon. After `InstantRecovery:AgeWarning` (24 hours) the session log warns and `BackdafuckupInstantRecoveryLongRunning` fires. Metrics and the other alerts: [Monitoring with Prometheus](#monitoring-with-prometheus).

**Swap files and the write limit:** a host without a swap datastore of its own puts each VM's swap file, as big as its memory, into the instant recovery's datastore, and powers the VM on only if that much is free there. The write limit and the free space of the overlay volume must leave room for it: the start refuses a limit below the VMs' memory plus 1 GiB and names the minimum (the host check in the start form shows whether the host has a swap datastore).

**When the write limit is reached:** the datastore reports no free space, and ESXi pauses the VM with the question *"There is no more space for virtual disk …"* (Retry or Cancel); vSphere HA stops protecting it. The session log says so once, naming the question. The VM cannot go on with that instant recovery: stop it (what it wrote is lost) and start again with a higher limit, or none. Stopping answers the question with Cancel itself, since vCenter powers off no VM that waits on a question.

**Limits:** vCenter only, one host per instant recovery (Migrate can change the host); disks that were encrypted are refused; a virtual TPM is not carried over (Windows boots, BitLocker with a TPM protector asks for its recovery key); disks left out of the backup start empty; physical RDMs are not in backups, so the VM runs without them.

**When the host cannot mount:** the session fails and names the host, the server address and export, and what the NFS server saw of each of the host's addresses, e.g. "192.0.2.21 has not reached this server on any of 111/tcp (portmapper), 20048/tcp (MOUNT), 2049/tcp (NFS): a firewall between them, or the host uses another of its addresses". Everything the start made is removed again.

#### Instant recovery on XCP-ng

- **How it runs:** the export becomes an NFS SR `bdfu-ir-<id>` of one host (`SR.introduce` with an identity derived from its name, a PBD for that host only, so the SR is not shared). XCP-ng's storage manager mounts `<export>/<SR uuid>`, where each disk is a *dynamic VHD* named `<VDI uuid>.vhd`: a view of the restore point's disk with every 2 MiB block allocated and its data in place (XCP-ng's scan reads the footer copy at the start of the file, which a fixed VHD has not); `SR.scan` makes them VDIs. The file is about 3 % larger than the disk; nothing is copied. The file `sm-hardlink.conf` there tells the storage manager that the SR has no hard links (it then renames instead, and creates no pool message about it). Only the host's own interface addresses may mount the export.
- **The VM:** an XCP-ng VM from its backed-up metadata (`import_metadata` onto the SR's VDIs), a computer from the pool's template for its Windows with its facts (as in [Restore as a VM](#computers-physical-machines); its Windows keeps its Xen drivers). New MAC addresses; the NICs pass **no traffic** (locking mode *disabled*) unless *Connect the NICs* is chosen; switch them on in Xen Orchestra. The VM's affinity is the host, and it is started there. SR and VM carry `other_config:backdafuckup.instant-recovery`; only objects with it are ever removed.
- **Migrate** moves each disk to the chosen SR while the VM runs (`VDI.pool_migrate`, one disk after the other). The SR must be attached to the VM's host (a shared SR, or one of that host); the VM must be running. Then the instant recovery's SR is unplugged and forgotten.
- **Stop** shuts the VM down hard and destroys it (its disks are only on the instant recovery's SR), then unplugs and forgets the SR (no file anywhere else is touched). Refused while the VM has a disk on another SR.
- **Limits:** disks up to 2040 GiB (the VHD limit of XCP-ng); one host per instant recovery; the firewall must let the host's addresses in, as for ESXi. Without hard links the storage manager cannot promise crash-consistent snapshots of the SR's disks; that only matters during the migration, which takes its own copy.

### The NFS server for instant recovery

Instant VM recovery runs a VM straight from a restore point: the backup server serves the restore point's disks as an NFS v3 datastore, which the ESXi host mounts. The NFS server is part of the backup server and is **off** until it is turned on in `appsettings.json` (Linux `/etc/backdafuckup/`, Windows `%ProgramData%\backdafuckup\`), followed by a restart of the service:

```json
"InstantRecovery": {
  "Enabled": true,
  "ListenAddress": "0.0.0.0",
  "PortmapperMode": "Automatic"
}
```

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Opens the ports below. |
| `ListenAddress` | `0.0.0.0` | An address of the backup server the hosts reach, or all. Each export accepts only the addresses of the host it was made for (ESXi: its VMkernel NICs; XCP-ng: its interfaces). |
| `AdvertiseAddress` | (empty) | The address the ESXi host mounts the datastore from. Empty: `ListenAddress` if it is one address, else the address of this server that routes to the host's VMkernel addresses. Set it when the hosts reach the server through NAT or a name. |
| `PortmapperMode` | `Automatic` | `Own`: the server answers the portmapper on port 111 itself. `System` (Linux): it registers its ports with the machine's rpcbind. `Automatic`: its own, or rpcbind on Linux when port 111 is taken or may not be bound. |
| `PortmapperPort`, `NfsPort`, `MountPort` | 111, 2049, 20048 | ESXi expects the portmapper on 111 and NFS on 2049. |
| `OverlayDirectory` | `<data directory>/instant-recovery` | Everything the recovered VMs write. Put it on a volume with room for it. |
| `FreeSpaceReserveBytes` | 10 GiB | Left free on that volume; beyond it the VM's writes fail with "no space". |
| `CacheBytes` | 2 GiB | Disk data of the restore points kept in memory, for all running instant recoveries together. |
| `MaxConcurrentSessions`, `MaxVmsPerSession` | 4, 8 | Instant recoveries at the same time (one datastore each), and VMs in one. |
| `AgeWarning` | 24 hours | A running instant recovery warns once it is older (migrate or stop it). |
| `WatchInterval` | 10 seconds | How often a running instant recovery looks at its VMs in vCenter (migrated or removed by hand). |

- **Linux:** binding port 111 needs `CAP_NET_BIND_SERVICE`, which the supplied systemd unit grants (`AmbientCapabilities`). If rpcbind runs (it does wherever `nfs-common` or `nfs-utils` is installed), `Automatic` registers with it. The kernel's NFS server (`nfs-server`) must not run: it holds port 2049.
- **Windows:** the Windows role *Server for NFS* holds ports 111 and 2049 and must not be installed. `install-service.ps1 -InstantRecoveryFirewall -NfsClients 192.0.2.11,192.0.2.12` adds firewall rules for the ports, limited to the given host addresses (ESXi VMkernel NICs, XCP-ng host interfaces; without `-NfsClients`, from any address).
- **XCP-ng** checks the server with `rpcinfo -s` before it mounts; the server's portmapper answers version 2, to which `rpcinfo` falls back.
- **When a port cannot be bound**, the backup server still starts. The log says which port, and which program holds it ("port 111/tcp is in use by rpcbind (pid 812)"), or that the capability is missing; an instant recovery tries again when it starts. The server logs the first contact of each client on each port, so a mount that fails tells a blocked port (the host never reached 2049) from a refused address.

### vCenter account

Create a role with these privileges and assign it to the backup account on the vCenter (with propagation), or on the datacenters, folders, resource pools and datastores used, including the proxy VMs:

| Area | Privileges |
|---|---|
| Datastore | Browse datastore · Low level file operations · Allocate space |
| Host → Configuration | Storage partition configuration (instant recovery: mount and unmount its NFS datastore) |
| Network | Assign network (restore) |
| Resource | Assign virtual machine to resource pool (restore) · Migrate powered on virtual machine · Migrate powered off virtual machine (instant recovery: migrate to production storage) |
| Virtual machine → Change Configuration | Add existing disk · Add new disk · Remove disk · Toggle disk change tracking · Modify device settings · Advanced configuration · Rename (restore to the original location) |
| Virtual machine → Edit Inventory | Create new · Remove (restore, and its cleanup when it fails) · Unregister (instant recovery: stop) |
| Virtual machine → Guest operations | Guest operation program execution · Guest operation modifications · Guest operation queries (agent installation through VMware Tools) |
| Virtual machine → Interaction | Power on · Power off · Guest operating system management (shutdown for restores) |
| Virtual machine → Snapshot management | Create snapshot · Remove snapshot · Revert to snapshot (quick rollback) |

## Backup from storage snapshots

For VMs on an **HPE Alletra MP** (B10000), the disks can be read from a snapshot of the array instead of from the VM snapshot. The VM snapshot is still taken (with guest processing as usual), then the array snapshot of the volume, then the VM snapshot is removed **before** the disks are read: it exists for seconds instead of the whole backup, so less changed data piles up in it and its removal is quick. So far for **XCP-ng LVM storage over iSCSI or FC (LVHD)**. **vSphere VMFS6 datastores** too: their disks are read from the snapshot LUN by **OpenVmfs**, an open-source VMFS6 reader (Apache-2.0) that this server includes. Like the LVHD reader it is experimental: it is only used when *Experimental readers* is on for the storage system, and it is checked on every run.

### Requirements

- **The array:** a WSAPI user with the role *edit* in a domain that holds the volumes (no other rights are needed), and the Virtual Copy licence. Add the array under *Storage Hardware → Storage Systems* (its certificate is pinned when added). The server finds which volume holds which SR by the LUN's WWN; only SRs on exactly one LUN can be used. Turn on each volume that may be used, one at a time. While the array answers that it is busy (HTTP 503 or 429, "busy", too many sessions), a call is tried again for about 90 s. A refusal for lack of rights names what was being done, the role it needs (edit in the volume's domain) and the roles the account has. *Edit* (pencil) changes the name, the account (an empty password keeps the stored one) or the address: saving signs in with the new settings first and changes nothing if that fails; a new address needs its certificate confirmed and must lead to the same array (serial number), since another array is a storage system of its own. Turned-on volumes, options and the server's objects on the array stay.
- **A backup proxy with SAN access** (Linux, see Backup proxies): `open-iscsi` installed (its initiator name, `/etc/iscsi/initiatorname.iscsi`, is shown on the proxy's page) and a network path to the array's iSCSI ports. On the array, a host object that lists this initiator name; the snapshots are presented to this host object only, never to a host set. The host object must be in the volumes' domain (or in a domain set that holds it): otherwise the presentation is refused before anything is made, and the message names both domains.

  *Storage Systems → Proxy access (iSCSI)* shows per proxy the host object that lists its initiator, or that none does, and the array's iSCSI addresses the proxy has to reach (TCP 3260). Create the host object on the array yourself, or with *Create host object…*: the dialog first reads the array (no host object lists the initiator yet, the name is free, the domain of the turned-on volumes) and shows the change, both as the REST call backdafuckup would send and as the line for the array's CLI, for example

  ```
  createhost -iscsi -persona 2 -domain <domain> -os Linux -comment "backdafuckup proxy proxy01" bdfu-proxy01 iqn.2004-10.com.ubuntu:01:0a1b2c3d4e5
  ```

  Nothing changes until *Create on the array* is clicked; the button needs an account with the role edit (with a browse account the dialog shows the CLI line to run as an array administrator). Persona 2 is Generic-ALUA, what HPE names for Linux hosts. backdafuckup never changes or removes host objects; to remove one later, `removehost <name>` once no backup uses it.
- **The proxy must leave a snapshot LUN alone:** its LVM must not activate the volume groups on it (an XCP-ng SR holds one), multipathd must not claim it (the proxy finds the LUN by its serial as a plain SCSI disk), and udisks2 must not run. **The agent makes these settings itself**, so that a proxy needs nothing beyond its installation: when it starts, and again when the list of missing settings changes (say, after open-iscsi was installed), it runs `backdafuckup-proxy prepare-san` as a short transient systemd unit (its service's sandbox keeps `/etc/lvm` read-only) and writes what it changed into its log (`journalctl -u backdafuckup-proxy`). It never does so while a disk is open. prepare-san:
  - starts iscsid once, so that open-iscsi generates the initiator name (Debian and Ubuntu do that only then), or writes one from `iscsi-iname`;
  - writes `activation/auto_activation_volume_list` with the machine's own volume groups (an empty list if it has none) into `/etc/lvm/lvmlocal.conf`, so that no other volume group activates by itself. A volume group made later on the proxy has to be added there. A devices file with only the local disks (`use_devicesfile = 1`), or a `global_filter` that ends in `"r|.*|"`, does as well. Do **not** set `global/event_activation = 0`: since LVM 2.03.15 no volume group activates at boot then;
  - stops and masks multipathd (only if the machine has no multipath devices; otherwise SAN access stays off on it) and udisks2 (`systemctl unmask` undoes it).
  
  It changes nothing while the proxy has iSCSI sessions (a backup may be reading). What it cannot do (open-iscsi not installed, multipath devices in use, an `activation` section of the admin's own in `lvmlocal.conf`) is left: until all of this holds, the proxy offers no SAN access and its line under *Backup Proxies* lists every missing setting with what to do. To manage a proxy's settings yourself, set `"prepareSan": false` in `/etc/backdafuckup-proxy/agent.json` (or `BDFU_PROXY_PREPARE_SAN=0` in its unit) and restart the agent; `backdafuckup-proxy prepare-san [--dry-run]` then does the same by hand.
- **Replicated volumes (HPE Peer Persistence):** a volume replicated synchronously to a second array has the same WWN on both, and the hosts see it through both. Add **both arrays** as storage systems and turn the volume on **on both**; each lists it as *primary* or *secondary*. Snapshots are taken only on the array where the volume is primary: the secondary has the hosts' writes only while its group runs in sync, and a snapshot of a stopped group would be an older disk than its change tracking says. The proxy needs a host object on both arrays. If only the secondary side is known, the VM is read from its VM snapshot as usual, and the log says why; after a switchover the role is checked again before every snapshot (*Refresh mapping* updates what the console shows).
- **Experimental readers** turned on for the storage system: the LVM and VHD layout on the LUN is read by backdafuckup itself (read-only, without activating anything).

### How a backup runs

Turn on *Backup from storage snapshots* in the job (Transport). **Groups:** before its first VM snapshot the job finds out where each VM's disks lie and puts the VMs whose disks lie on the same turned-on volumes of one storage system into a group (the session log lists the groups, and each other VM with the reason it is read from its VM snapshot). A group's VM snapshots are taken together (on XCP-ng one after another per SR, as always), then **one array snapshot per volume serves the whole group**, all their VM snapshots are removed, and the VMs are read in the job's *VMs in parallel*: however few VMs are read at once, the VMs of a volume share one array snapshot. While one group is read, the next group's VM snapshots are taken. *Limit VMs per array snapshot to N* in the job splits the VMs of a volume into groups of N, each with its own array snapshot (by default there is no limit: the more VMs share one, the longer the first VM snapshot waits for the last). The storage system's *Batch window* is how long a group waits for the snapshot of its next VM. For each VM of a group:

1. VM snapshot (guest processing as usual), the changed blocks since the previous backup are asked for.
2. Array snapshot of the volume, read-only, named `bdfu-…-01`, with this server's id in its comment and an expiry (6 hours by default, moved forward while it is read). It is taken once every VM of the group has its VM snapshot (or dropped out) and covers the whole group.
3. The snapshot is presented to the proxy's host object, the proxy logs in and opens the LUN read-only.
4. Each disk's chain is found on the LUN and compared with what XAPI reported (volume group of the SR, logical volumes and their sizes, the VHD chain and its links). Any difference, or the storage manager working on the chain (coalesce, clone), keeps the VM on the normal path.
5. **Verify mode** (the first backups per reader and storage system, *Verify runs*, 5 by default): 16 regions of up to 1 MiB of each disk, spread over the blocks this backup reads, are read from the array snapshot and from the VM snapshot (NBD) and compared.
6. The VM snapshot is removed (its change tracking data is kept for the next incremental), and the disks are read from the array snapshot.
7. When the last VM of the group is done, the LUN is closed on the proxy, the presentation removed and the snapshot deleted.

**On vSphere** (with the VMFS reader): the disk read is the one *under* the VM snapshot, which the host closed for writing when it took the snapshot; the array snapshot waits at least 2 s after the last VM snapshot of its batch (*Gap after VM snapshot*), so that the host has written the disk's block map. A disk a host still had open for writing (an independent disk, say) is refused and the VM read through HotAdd. So is a disk the reader does not read: a raw device mapping, an encrypted disk (or one with another I/O filter), a datastore that is not VMFS6, a legacy sparse delta, a snapshot chain that leaves the datastore, or a layout the reader has not verified; the log names which, and the fallback metric carries it as `vmfs_unsupported_<why>`. The VMFS reader is used only from a disk's second backup on, so that every run is checked against the previous restore point; VMs that already had snapshots are fine, datastores on several LUNs are not. The reader's format text names the VMFS version and the OpenVmfs version (for example `VMFS 6.82 (OpenVmfs 0.4.2)`); a server update with a new OpenVmfs version starts verify mode again. Verify mode is also kept **per ESXi version**: the version that counts for a datastore is the highest among the hosts that mount it. A datastore written by an ESXi version the reader has not verified yet (after an ESXi update, or a second cluster on the same storage system) is verified on its own, and the log says so; datastores of versions already verified are not affected, so jobs of two clusters taking turns do not start verify mode over. *Storage systems* lists the versions with their verify runs.

Every incremental backup also compares 32 regions that change tracking reports as unchanged with the previous restore point. **Any difference switches the reader off** for that storage system (the console shows why, the alert `BackdafuckupArrayReaderSwitchedOff` fires): a difference in verify mode sends that VM to its VM snapshot, which still exists; a difference in the unchanged regions fails the backup of that VM, since its VM snapshot is gone, and no restore point is kept. From then on VMs on that storage are read from their VM snapshots until *Turn back on* under *Storage systems*; verify mode then starts again. Report such a case with the session log.

Every other VM, and every VM where a step fails before its VM snapshot is removed, is read from its VM snapshot; the log says why, and `bdfu_array_fallback_total` counts it. **Failover to standard backup** (job, on by default) decides what happens when the array path fails for a VM that was meant to use it (the array snapshot, the proxy's login, its disks on the LUN, verify mode, releasing the VM snapshot early): on, the VM is read from its VM snapshot as described; off, the VM fails with the reason and the job's retries try again, so a VM snapshot never stays for a whole backup. VMs not meant for the array path (not on a turned-on volume, or a disk's first backup through the VMFS reader) are read as usual either way.

### Leftovers

Every array object is recorded before it is created. After a crash, the cleanup removes presentations, then snapshots, then VM snapshots. Every ten minutes the server also looks for objects of its own on the array that no record names and removes them when they are older than two hours. Objects are only removed when the array confirms they are ours: the `bdfu-` name, this server's id in the comment, a snapshot of the recorded volume, not presented elsewhere. Nothing else on the array is ever changed. The array's own expiry removes a forgotten snapshot in any case.

## Kubernetes namespaces

backdafuckup backs up namespaces of Kubernetes clusters, with their objects and the data of their PVCs, or a whole cluster. It restores:
- the whole namespace, into the same cluster or another one;
- apps and workloads;
- single PVCs;
- single objects;
- files of a PVC;
- a whole cluster from one run, into the same cluster or another one.

It was built for RKE2 on vSphere with the vSphere CSI driver. Any CSI driver with volume snapshots works the same way. Volumes without snapshots (NFS, hostPath and local PVs; with the optional node agent also other CSI volumes and pod volumes such as emptyDirs) are backed up file by file.

### Requirements

| Item | Notes |
|---|---|
| Cluster | Tested with RKE2 1.32 and vSphere CSI 3.6.3. Either the backup server reaches the API server, or the cluster's pods reach the backup server (an agent, see below). |
| Volume snapshots | The snapshot CRDs and the snapshot controller (RKE2 ships both), the CSI driver's snapshotter, and a VolumeSnapshotClass for the driver (`deletionPolicy: Delete`). PVCs on NFS, hostPath and local volumes are backed up file by file without snapshots; CSI volumes without a snapshot class only with the node agent (see [Volumes without snapshots](#volumes-without-snapshots-file-by-file)). |
| vSphere CSI | 3.5 or later. 3.3.1 is end of life and not supported on Kubernetes 1.32. vSphere allows 3 snapshots per volume by default and costs I/O for each; backdafuckup keeps a snapshot only while its volume is read. |
| Container registry | For the mover image: reachable by the backup server (push) and the cluster's nodes (pull). |
| Server address | *Guest agents → Settings → server address*: the mover pods connect to it, like the guest agents. |

### Connect a cluster

1. Open *Sources → Kubernetes Clusters → Setup manifest* (for a cluster that is connected already: *Setup manifest* in its row). Copy or download `backdafuckup-setup.yaml`.
   - Turn *With the restore role* off for an account that only backs up.
   - Turn *With the node agent* on to read pod volumes and CSI volumes without snapshots (see [The node agent](#the-node-agent)).
2. Apply it with `kubectl apply -f backdafuckup-setup.yaml`, or as a Fleet bundle. It creates:

   | Object | Purpose |
   |---|---|
   | Namespace `backdafuckup-system` with `pod-security.kubernetes.io/enforce: baseline` | The work namespace: temporary PVCs and the mover pods |
   | ServiceAccount `backdafuckup` and its token Secret `backdafuckup-token` | The account the server uses |
   | ClusterRole `backdafuckup-backup` | List and watch every object, Secrets included; `get` only on the kinds it reads by name (core objects, workloads, CRDs, StorageClasses, snapshots), never on `*/*`, which would include `nodes/proxy`: the kubelet's API, and through it exec in any pod. Create and delete VolumeSnapshots and VolumeSnapshotContents. `get` and `create` on `pods/exec`, for hooks and the node agent (an exec over a WebSocket is authorised as `get`). PersistentVolumes, for the read-only copies of volumes read file by file |
   | Role `backdafuckup-work` in `backdafuckup-system` | PVCs, pods and Secrets of the work namespace; patch the agent's Deployment `backdafuckup-agent` (its image) |
   | Namespace `backdafuckup-node` and its DaemonSet (optional, *With the node agent*) | See [The node agent](#the-node-agent) |
   | ClusterRole `backdafuckup-restore` (optional) | Create, change and delete objects in every namespace: restores, and the mover pod of a file restore in the PVC's namespace. `bind` and `escalate` on roles and ClusterRoles, to restore RoleBindings to `admin` or `edit` and the ClusterRoles of a whole cluster. Together this is as much as cluster-admin. |

3. Read the token and the cluster CA. The commands are in the manifest's header:
   ```sh
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.token}' | base64 -d
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.ca\.crt}' | base64 -d
   ```
4. Choose *Add cluster* and enter:
   - the API server's host name or IP address and port, as in the kubeconfig's server URL, without `https://`;
   - a display name;
   - the token;
   - the cluster CA certificate (PEM).

   The server trusts an API server whose certificate that CA signed for the address. The token is stored encrypted, like credentials.
5. The inventory lists the namespaces and their PVCs. *Backup of its data* shows how each PVC's data is backed up:
   - *snapshot*: its driver has a VolumeSnapshotClass;
   - *files*: an NFS, hostPath or local volume, read through a read-only copy of its PV; or a CSI volume without a snapshot class that a running pod has mounted on a node with the node agent;
   - *objects only*: none of these, with the reason.

   *Pod volumes* lists the workloads' volumes that are not PVCs and what containers write into their own file systems; *Usage numbers* gives them sizes (see [Pod volumes](#pod-volumes-and-container-file-systems)). *Rescan* reads the inventory again.

### Through an agent (clusters the server cannot reach)

When the backup server cannot reach a cluster's API server (a firewall or NAT in between), an agent in the cluster connects out to the server instead.

**How it works:**
- The agent is the mover image in agent mode: a Deployment `backdafuckup-agent` in `backdafuckup-system`.
- It keeps a WebSocket to the server open (`/api/agent/clusters/<id>/control`, TCP 9555).
- For every connection the server's Kubernetes client opens to the API server, the agent opens a WebSocket of its own and joins it to a TCP connection to the API server in the cluster (`kubernetes.default.svc`).
- TLS runs from the server through the agent to the API server, so the agent sees no request. Exec for hooks goes through the tunnel too.
- On this server the cluster gets a port on the loopback address that the client connects to. The server checks the API server's certificate against the cluster CA and the name `kubernetes.default.svc`.
- The agent sends its ServiceAccount token and the cluster CA. It sends the token again whenever the kubelet renews it. The server keeps both in memory only.
- The agent authenticates with the cluster's **connect token**, which only the setup manifest holds.

**To add a cluster this way:**
1. Set the server address under *Guest agents → Settings* and the mover image's registry (below).
2. *Add cluster → Through an agent in the cluster*, with a display name.
3. The console shows the setup manifest with the agent. It contains:
   - the roles as above;
   - a Secret `backdafuckup-agent` with the connect token;
   - the pull secret in *Create* mode;
   - the Deployment, with the image by digest.

   The mover image is pushed first if needed. Keep the manifest like a password.
4. Apply it. Once the agent connects, the server reads the cluster and fills its inventory; the wizard waits for that.

**An existing cluster** changes to agent access with *Reach it through an agent* on its page. Jobs and restore points stay. The stored ServiceAccount token and pins are replaced by the connect token, and *Setup manifest with the agent* shows the manifest to apply. Going back to direct access means adding the cluster's token again.

**The agent pod:**
- It runs as user 1654, not as root, without capabilities, with a read-only root file system.
- Resources: 50m CPU and 64 MiB requested, 256 MiB limit.
- It needs no permissions of its own; the server's calls use the ServiceAccount's roles.
- The mover pods of backups and restores still connect to the server directly (TCP 9555), as with direct access.

**Status:** the cluster list shows *agent online* with its pod and node, or *agent offline* since its last contact. While the agent is offline, backups and restores of the cluster fail with "The agent of cluster … is not connected to this server".

**Updating the agent:** the server keeps the agent's image at its own mover image.
- When the agent connects (after a server update, the server restarts and the agent reconnects), the server compares the image of the Deployment with its own. If they differ, it pushes its image when needed and patches the `agent` container's image; the agent restarts with it and connects again.
- It waits while sessions of clusters run, because the tunnel is down for the restart.
- The permission to patch the Deployment comes from the restore role, or, in a manifest without it, from the work role of manifests since this version. A backup-only cluster with an older manifest needs it applied once more; until then the server log says so.

### The mover image

Volume data moves through mover pods: a small Linux container with the .NET mover on Ubuntu 24.04 "chiseled". The server ships it and pushes it to your registry. Set it up under *Kubernetes Clusters → Mover image*:

- **Registry and repository:** the registry API's host name and port, without `https://`, and the image path. For Nexus, use the Docker connector of a hosted repository.
- **Push user and password:** an account that may push to the repository.
- **User-Agent:** the default starts like the Docker client's, because proxies in front of registries often let only Docker clients through.
- **Pull secret**, one of three:
  - *Create* (the default): `backdafuckup-registry` in `backdafuckup-system`, from an optional read-only pull user, otherwise from the push user;
  - *Existing*: a docker-registry Secret there that you name, e.g. one a reflector copies in;
  - *None*: the nodes pull without a login.
- **Push:**
  - The server pushes the blobs the registry lacks, then the manifest.
  - The tag is `<version>-<digest prefix>`, so registries that forbid redeploying a tag accept every build.
  - Pods use the image by its digest, so the mover always matches the server.
  - After a server update, a backup pushes the new image itself before its first snapshot. A missing registry therefore stops a run before anything is created.
- **TLS to the server:** the mover pods check the server certificate against its pins, like the guest agents. With a certificate from your own CA, set `Agent:ServerPins`, because the image contains no internal CAs.

**The mover pods in `backdafuckup-system`:**
- They run as root, because block devices belong to root.
- They have no capabilities, no privilege escalation, a read-only root file system and seccomp `RuntimeDefault`.
- Resources: 100m CPU and 64 MiB requested, 256 MiB limit.
- This is why the work namespace enforces the Pod Security level "baseline".

### Backup jobs

Create a job under *Backup Jobs → New* with the kind *Kubernetes namespaces*, a cluster and its namespaces. Schedule, retention and repository work as for VMs. Guest processing does not apply to clusters and is refused.

**Namespaces by their labels:**
- *And every namespace with these labels* takes a label selector as `kubectl -l` does: `key=value`, `key!=value`, `key in (a,b)`, `key notin (a,b)`, `key`, `!key`. Separate requirements with commas; all of them have to hold.
- Each run asks the cluster which namespaces have the labels then, so a namespace that gets them later is backed up from its next run on. The work namespace is never included.
- The editor shows which namespaces of the inventory have the labels now. The session log names the namespaces each selector matched.
- A selector that matches no namespace gives a warning. A run with nothing left to back up ends with *Warning*.
- *Backups & Restore* lists the namespaces with their restore points, not the selector.

Each run makes one restore point per namespace:
1. **Objects:**
   - What is read: every object of the namespace, in the API's preferred version. That covers the built-in kinds (core, apps, batch, networking, policy, RBAC, autoscaling) and every namespaced custom resource, in its storage version.
   - Also read: the namespace itself, the PVs and StorageClasses of its PVCs, and the CRDs that have objects in it.
   - Left out: events, endpoints and leases, because the cluster makes them. A kind the account may not list gives a warning.
2. **Pre-hooks**, see below.
3. **Snapshots:** one VolumeSnapshot per PVC that has a snapshot class, taken one after another. Then the post-hooks run, unless volumes are read file by file (step 5).
4. **Data, one volume after another:**
   - The snapshot is exposed in `backdafuckup-system`: a VolumeSnapshotContent and VolumeSnapshot on the same snapshot, with `snapshot.storage.kubernetes.io/allow-volume-mode-change`, and a block PVC from it.
   - A mover pod reads the device and sends its non-zero blocks to the server. The server stores them like a VM disk, with dedup and compression.
   - Then the pod, the PVC and both snapshots are deleted.
5. **Volumes without snapshots, file by file:** NFS, hostPath and local PVCs, CSI volumes without a snapshot class and pod volumes asked for (see below). Then the post-hooks run: Velero's order, pre-hook → snapshots → file reads → post-hook.

**What to expect:**
- **Every run reads every volume in full.** CSI drivers of vanilla clusters have no changed block tracking. The repository stores only the chunks that changed, and the session log notes the full read as information.
- **The copy takes time.** On vSphere the block PVC is a full copy of the snapshot on the same datastore, made before the mover starts. The server waits up to 4 hours for the mover.
- **PVCs whose data cannot be read** (a CSI volume without a snapshot class and no node agent, a block-mode PVC without snapshots, a hostPath PV that no pod uses) are backed up as objects only. The restore point and the session log say why.

**Hooks** use Velero's annotations on the pod, so existing annotations keep working:

| Annotation | Meaning |
|---|---|
| `pre.hook.backup.velero.io/command` | The command as a JSON array, e.g. `["redis-cli", "save"]`. It runs in the pod before the first snapshot. |
| `pre.hook.backup.velero.io/container` | The container; default: the pod's first. |
| `pre.hook.backup.velero.io/on-error` | `Fail` (the default): the namespace is not backed up. `Continue`: the backup goes on and is crash-consistent with a warning. |
| `pre.hook.backup.velero.io/timeout` | Default `30s`; `s` and `m` are understood. |
| `post.hook.backup.velero.io/…` | The same, after the last snapshot, or after the volumes read file by file. Post-hooks also run when a snapshot or a read fails. |

Only running pods run hooks, through `pods/exec`.

**Consistency:**
- Each volume is crash-consistent at the moment of its snapshot. The volumes of a namespace are captured one after another, because vSphere has no group snapshots.
- When every pre-hook succeeded, the restore point is *app-consistent (hooks)*.
- A failed hook with `on-error: Continue` makes it crash-consistent with a warning.
- Volumes read file by file are read while in use, not at one point in time: the consistency names them and the number of files that changed while they were read.

**The whole cluster:** turn on *Back up the whole cluster* in the job editor.
- Each run backs up every namespace of the cluster at that time, except those left out:
  - *Leave out what the cluster's platforms make* (on by default): the namespaces of the platforms detected at that run (see [Platforms](#platforms)), so a new platform or a catalog update reaches the job. In the job object this is `@platform`.
  - *Also leave out*: names, or patterns with `*`.
  - `backdafuckup-system` is always left out.
  - Jobs saved before platforms were detected keep their fixed list (`kube-system`, `kube-public`, `kube-node-lease`, `cattle-*`, `fleet-*`, `cluster-fleet-*`, `local`). The job editor offers *Use the platform's list*.
- Each run also makes a restore point *Cluster-scoped objects* (`@cluster`):
  - **Included:** the CRDs and their cluster-scoped objects (for example cert-manager's ClusterIssuers), the ClusterRoles and ClusterRoleBindings people made, and the StorageClasses, VolumeSnapshotClasses, IngressClasses, PriorityClasses and RuntimeClasses. The webhook configurations are included for the record.
  - **Left out:** what the cluster's platforms make (system and default roles, a distribution's or manager's roles and webhooks, the CRDs the platforms install), the snapshot API's CRDs, backdafuckup's own objects, nodes, APIServices. The log counts them per platform.
- The session log names the platforms of the run, the namespaces it backs up, and those the platforms' list left out, per platform.

**Secrets:** the restore point holds the namespace's Secrets with their values.
- The repository protects them like disk images, through its file permissions.
- There is no encryption at rest yet.
- The console shows the keys of a Secret, never its values.

### Volumes without snapshots (file by file)

Volumes that no CSI snapshot can reach are read file by file into the repository: each file's content is stored in chunks like disk data (deduplicated across runs and clusters), each folder as a listing with owners, modes, times and inode numbers. Two readers:

- **A read-only copy of the PV** (NFS, hostPath and local PVs; no extra rights):
  - In `backdafuckup-system` the server makes a PV with only the volume's source, node affinity, mount options and capacity, forced to `ReadOnlyMany`, `Retain`, no StorageClass, read-only (`nfs.readOnly`), hostPath `type: Directory`, bound ahead to a PVC there. Annotations (above all the provisioner's), finalizers and the reclaim policy are never copied, so deleting the copy never touches the export or its folder. It carries the label `backdafuckup.io/shadow-of`.
  - A mover pod mounts it read-only and reads the files. It runs as root with `DAC_OVERRIDE` (read every file), `SETUID` and `SETGID` (see `root_squash` below), 512 MiB memory limit, on the node of a pod that uses the volume when there is one.
  - A hostPath PV without node affinity has its data on one node: it is read on the node of the pod that uses it; with no such pod it stays objects only.
  - The mover may take up to 15 minutes to connect (mount). While it waits, the session log reports the pod's state and the warning events of its PVC.
  - Afterwards the pod, the PVC and the copy of the PV are deleted, the PV last. backdafuckup deletes no other PV: only one with `app.kubernetes.io/managed-by: backdafuckup` and `Retain`.
- **The node agent** (CSI volumes without a snapshot class; see [The node agent](#the-node-agent)): it reads the volume where the kubelet has mounted it for a running pod (`pods/<uid>/volumes/kubernetes.io~csi/<pv>/mount`). A volume that no running pod has mounted, or on a node without the agent, stays objects only. Block-mode PVCs cannot be read this way.

**What is kept:** files, folders, symbolic links, hard links (stored once), FIFOs and device files (as entries), owners, modes, modification and change times, sparse regions (holes are not stored). Not kept: extended attributes and ACLs; access times are not recorded, so unchanged folders deduplicate.

**Incremental runs:** each run compares the volume with the job's newest restore point that has it ("compared with the restore point of …"). A file whose size, modification and change times and inode are unchanged is taken from that restore point without being read; the server checks every such file against its own copy of the previous listing. Files that changed during the previous read are read again. The log names the files and bytes not read again. A run whose data is all file by file and all compared is an *Incremental* restore point. *Active full* reads every file.

**`root_squash`:** an NFS export that maps root to nobody refuses root a file or folder that only its owner may read. The mover then reads it as its owner, or else as its folder's owner (`setfsuid`/`setfsgid`); nothing to do, and the run log does not mention it. A file it cannot read even so is a warning with its path, whom the mover also tried and the reason, e.g. "Volume data: 1 entry not read: locked.bin: cannot open the file (also tried as its owner 1000:1000): Permission denied." Such a file's mode lets not even its owner read it; the restore names it as not read at the backup.

**Changes while reading:** a file that changed while it was read, or less than 2 seconds before, is flagged (the consistency counts those that changed while read) and read again by the next run. Use pre- and post-hooks to make the application hold still (e.g. `["redis-cli", "save"]`, or a database's checkpoint) if the files must be consistent with each other.

### Pod volumes and container file systems

Data that is not in a PVC is not backed up unless asked for: an emptyDir, an inline CSI volume, or what a container writes into its own file system (its writable layer). backdafuckup names it, with its size when the cluster has usage numbers.

**Asking for pod volumes** (Velero's annotations, so existing annotations keep working):

| Where | Meaning |
|---|---|
| Pod annotation `backup.velero.io/backup-volumes` | The pod's volumes to back up, comma-separated, e.g. `cache,uploads`. |
| Job switch *Back up every pod volume that is not a PVC* | Every pod volume of the job's namespaces, except those in `backup.velero.io/backup-volumes-excludes`. |

- **Never read:** hostPath volumes (their data belongs to the node), a pod's own NFS mounts (give them a PV and PVC), ConfigMaps, Secrets, projected and downward API volumes, and what a platform puts into pods (e.g. Istio's sidecar volumes; a platform's volumes in its own namespaces).
- **Reading them needs the node agent.** Without it, or without an agent pod on the volume's node, volumes asked for are a warning ("asked for, not backed up … needs the node agent") and the run ends *Warning*.
- **Volumes not asked for** are named in the log as information, as a warning from 100 MiB.
- **Container file systems** are never backed up. The log names the containers that wrote most (writable layer from 100 MiB as a warning, else by write rate).
- **The inventory**, tab *Pod volumes*: each workload's volumes with kind, size, size limit and whether they are asked for; the platforms' volumes hidden; read-only hostPath mounts left out. The namespaces show how many pod volumes they have and how much data is outside PVCs.

**Restore:** pod volumes come back as files: browse, download, *Into a PVC of the namespace (mover pod)*, or onto a share. A namespace restore starts the pods with empty volumes and names where their files are; backdafuckup does not change workloads (no init container), because emptyDir data lives only as long as its pod.

### Usage numbers

*Kubernetes Clusters → (cluster) → Usage numbers* gives the inventory and backups the sizes of pod volumes, containers' writable layers and PVCs, and containers' write rates. Two sources; the node agent's numbers come first where both have one:

- **The node agent:** the kubelets' statistics (`/stats/summary`) of every node.
- **Prometheus:** a Prometheus API that has the cluster's storage metrics. Enter:
  - its URL (this server queries it at each scan and backup, so it must reach the address);
  - an optional user and password (basic authentication) or a token (bearer), stored encrypted;
  - TLS: the system's CAs, a CA certificate (PEM), or, after a test that shows an untrusted certificate, that certificate pinned;
  - an optional label filter for a Prometheus of several clusters, e.g. `cluster="prod"`;
  - optionally other queries. The defaults:

    | Numbers | Default query (metric) |
    |---|---|
    | Pod volumes | `ephemeral_storage_container_volume_usage` (the ephemeral-storage-exporter) |
    | Writable layers | `ephemeral_storage_container_rootfs_used_bytes` (the ephemeral-storage-exporter) |
    | PVCs | `kubelet_volume_stats_used_bytes` |
    | Write rates | `rate(container_fs_writes_bytes_total[1h])` (cAdvisor) |

    `$namespace` becomes the namespace, `$filter` the label filter. Each query gives series with the labels `namespace` (or `pod_namespace`), `pod` (`pod_name`) and `volume` (`volume_name`), `container`, or `persistentvolumeclaim`.
- *Test* runs every query and names how many series each found, or what failed.
- **NFS and hostPath PVCs get no size from the kubelet:** it measures the file system the volume is on, which for an NFS export is the whole export. A size larger than the PVC's capacity is ignored too.

### The node agent

The node agent is optional. It reads what the API cannot reach: pod volumes asked for (emptyDirs, on disk or in memory, and inline CSI volumes), CSI volumes without a snapshot class that a running pod has mounted, and the kubelets' usage numbers.

**Install it:** *Setup manifest* (or *Setup manifest with the agent*) with *With the node agent* on, then apply the manifest. It needs the mover image (pushed first if needed) and the server address under *Guest agents → Settings*, like the movers. It adds:

| Object | Purpose |
|---|---|
| Namespace `backdafuckup-node` with `pod-security.kubernetes.io/enforce: privileged` | Pod Security allows its host path mount only at "privileged". |
| ServiceAccount `backdafuckup-node`, ClusterRole and binding `backdafuckup-node` | `get` on `nodes/stats` only: the kubelet's statistics, never `nodes/proxy`. |
| Role and RoleBinding `backdafuckup-node-update` | The server's account may patch the DaemonSet `backdafuckup-node` (its image), nothing else there. |
| DaemonSet `backdafuckup-node` | One pod per node, control-plane and tainted nodes included (tolerates every taint). |

**The agent pod:**
- The mover image with `BDFU_MOVER_MODE=node`. 20m CPU and 64 MiB requested, 512 MiB limit.
- Root (uid 0), all capabilities dropped but `DAC_READ_SEARCH` (read every file and folder), no privilege escalation, read-only root file system, seccomp `RuntimeDefault`, no host network.
- The kubelet's directory (from the cluster's platform, e.g. `/var/lib/kubelet`) mounted read-only with `HostToContainer` propagation, so volumes the kubelet mounts later are seen. No other host path.
- Its self-check at start: its own pod's folder must be there, else the kubelet directory is wrong for the platform (set the platform by hand); the pod log says so.

**How the server uses it:**
- It finds the running agent pods by their label and reaches the one on the volume's node by exec (`/app/backdafuckup-mover node-request`), sending the request on standard input, never in the command (the API server's audit log keeps commands).
- A request names an operation (`check`, `read` or `stats`), and for a read the pod's UID, the volume and a one-time channel token. The agent builds the path only from the kubelet's fixed patterns (`pods/<uid>/volumes/kubernetes.io~empty-dir/<name>`, `kubernetes.io~csi/<name>/mount`) and refuses any other name.
- It sends the files to its own configured server address, checked against its pins, like the movers. At most 2 reads run at once per node.
- The kubelet's statistics come from `https://<node IP>:10250/stats/summary` with the agent's token. TLS is always checked: against the cluster CA for the node's address (RKE2), else against the kubelet's own certificate in its directory (kubeadm and kind sign their own). With neither, there are no kubelet numbers.

**Updates:** the server keeps the DaemonSet at its own mover image. It patches the image when it differs: at *Rescan*, and for a cluster reached through its agent when that agent connects (after a server update), but not while a session of the cluster runs.

**Remove it:** `kubectl delete namespace backdafuckup-node` and `kubectl delete clusterrole,clusterrolebinding backdafuckup-node`; apply the setup manifest without the switch.

### Platforms

Kubernetes distributions, cluster managers and addons make objects of their own, and make them again: namespaces like `kube-system` or `cattle-system`, roles, webhooks, the CRDs they install, records such as Rancher's App objects. backdafuckup knows these from a catalog of platforms and recognises a cluster's platforms by what it shows: its version, its API groups, its namespaces, a sample of nodes (provider ids, labels, annotations) and its CSI drivers.

- **When:** at every scan (adding, *Rescan*, the agent's connect) and at the start of every backup run. The clusters page names them (*Platform*, e.g. "RKE2 · Rancher · Fleet"); its *Platform* tab lists what gave each away.
- **What they decide:**
  - which namespaces a whole-cluster job leaves out with the platform's list;
  - what the cluster-scoped objects leave out;
  - what a restore leaves out as made by the platform: into another cluster everything the source's platforms made (they make their own there); into any cluster what they make in every namespace (e.g. OpenShift's image pull secrets, Istio's root CA ConfigMap);
  - which labels and annotations mean nothing in another cluster (e.g. Rancher's project fields);
  - CRDs a platform installs never come from a backup. Objects of such an API (e.g. RKE2's HelmCharts, OpenShift's Routes) go into a cluster that has it; elsewhere they stay out, named in the preview and the log.
- **Restore points** record the platforms of their run; restores use those. Restore points from before platforms were recorded are restored with the rules of that time (Kubernetes, RKE2, k3s, Rancher, Fleet, Calico, Cilium, vSphere CSI).
- **Set by hand:** *Platform → Set platforms…* chooses them instead of detecting them (for a cluster whose platform is not recognised, or not readable); *Set by hand* off detects them again.

| Platform | Kind | Tested | Recognised by | Leaves out (namespaces) |
|---|---|---|---|---|
| Kubernetes | base | yes | always | `kube-system`, `kube-public`, `kube-node-lease` |
| RKE2 | distribution | yes | version `+rke2r…`, node annotation `rke2.io/node-args` | — |
| k3s | distribution | no | version `+k3s…`, node annotation `k3s.io/node-args` | — |
| kind | distribution | yes | provider id `kind://` | `local-path-storage` |
| OpenShift | distribution | no | API group `config.openshift.io`, namespace `openshift-config` | `openshift`, `openshift-*` |
| GKE | distribution | no | version `-gke.`, provider id `gce://`, node label `cloud.google.com/gke-nodepool` | `gke-managed-*`, `gke-system`, `gmp-system`, `gmp-public` |
| EKS | distribution | no | version `-eks-`, node label `eks.amazonaws.com/nodegroup` | `amazon-cloudwatch`, `amazon-guardduty` |
| AKS | distribution | no | node label `kubernetes.azure.com/cluster`, provider id `azure://` | `gatekeeper-system`, `app-routing-system` |
| MicroK8s | distribution | no | node label `microk8s.io/cluster=true` | — |
| k0s | distribution | no | version `+k0s` | — |
| Tanzu Kubernetes Grid | distribution | no | version `+vmware.`, namespace `tkg-system` | `tkg-system`, `vmware-system-*` |
| Rancher | manager | yes | namespace `cattle-system`, API group `management.cattle.io` | `cattle-*`, `local` |
| Fleet | manager | yes | namespace `cattle-fleet-system`, API group `fleet.cattle.io` | `fleet-*`, `cluster-fleet-*`, `cattle-fleet-*` |
| Calico / Canal | addon | yes | API groups `crd.projectcalico.org`, `operator.tigera.io` | `calico-system`, `calico-apiserver`, `tigera-operator` |
| Cilium | addon | no | API group `cilium.io` | `cilium-secrets` |
| vSphere CSI | addon | yes | CSI driver `csi.vsphere.vmware.com`, API group `cns.vmware.com` | `vmware-system-csi` |
| Istio | addon | yes | API group `networking.istio.io` | — (its root CA ConfigMap in every namespace) |
| Antrea | addon | no | API group `crd.antrea.io` | — |
| Longhorn | addon | no | CSI driver `driver.longhorn.io`, API group `longhorn.io` | `longhorn-system` |

*Tested* means checked in the lab; the other platforms' rules come from their public documentation, named in the catalog (`src/Backdafuckup.Kubernetes/Platforms/platforms.json`). For a platform that is not recognised or not right, `scripts/k8s-platform-facts.sh` (read-only; kubectl and jq) prints what detection looks at, with node names, label values and namespaces that may be internal replaced, for a test fixture.

**OpenShift (untested):** mover pods run as root, so the backdafuckup ServiceAccount needs an SCC that allows it (for example `anyuid`), which the setup manifest does not create. A namespace's UID range (`openshift.io/sa.scc.*`) is kept in another cluster on purpose: restored volume data keeps its owners, which pods of a new range could not read.

### Restore

*Backups & Restore → Restore* on a namespace offers three ways:

**Namespace, apps or PVCs:**
- **What:**
  - **Whole namespace.**
  - **Apps and workloads.** Workloads are grouped by `app.kubernetes.io/instance`, else by the Helm release, else by `app.kubernetes.io/name`. A workload brings what it needs:
    - the ConfigMaps and Secrets of its volumes and environment, and its pull secrets;
    - its ServiceAccount, with the Roles and RoleBindings that name it;
    - its PVCs (a StatefulSet's from its claim templates);
    - the Services that select its pods and the Ingresses to them;
    - its HPA and PDBs.
  - **Single PVCs**, also under new names next to the originals.
- **Where:** the original namespace or another one, created when missing.
- **Existing objects** are left as they are, or replaced on request.
  - A PVC with data that already exists stops the restore before anything is written.
  - The exception is *Replace the PVCs in place* (below).
- **Order and cleaning:**
  - Objects go in Velero's order: CRDs, namespace, StorageClasses, PVCs, Secrets, ConfigMaps, ServiceAccounts, roles, Services, custom resources, workloads.
  - They are restored without uid, resourceVersion, timestamps, owner references, status and managed fields.
  - Objects made by a controller are not restored, nor what the cluster makes itself: ServiceAccount tokens, `kube-root-ca.crt`, the default ServiceAccount.
- **Volume data:**
  - A mover writes the image into a new block PVC in `backdafuckup-system`, on the original StorageClass.
  - A snapshot of it is exposed in the target namespace, and the PVC is created from that snapshot. This needs the snapshot class, and on vSphere it costs one more full copy of the volume.
  - Once the PVC is bound, the snapshots and the work PVC are deleted. A PVC may take up to 6 hours to be bound.
  - Why not hand the written volume to the PVC directly: on vSphere, deleting a CSI PV object, even with `Retain`, makes the driver's syncer unregister the volume. The volume can then be neither detached nor deleted until the syncer's next full sync.
- **Replace the PVCs in place** (with typed confirmation):
  1. The controllers of the pods that mount the PVC (Deployment, StatefulSet, ReplicaSet, ReplicationController) are scaled to 0. Their replica counts go into the artifact ledger, so a crash still scales them back.
  2. The PVC is deleted and created again from the restored volume.
  3. The controllers are scaled back.

  A pod of a DaemonSet or Job, or one without a controller, stops the swap before anything changes. In the lab a Redis StatefulSet was down for about 9 s.
- **A restore that does not complete removes what it created:** a namespace it created, with everything in it; otherwise each object it created. Work PVCs and snapshots go through the ledger.

**Into another cluster:** choose the cluster under *Where*.
- **StorageClasses:** classes the target lacks start on its default class. Choose another one per class under *Volumes in the target*.
- **Preview:** before anything is written, it shows each PVC's class and data path in the target, and what stops the restore. It covers what you chose: with apps or single PVCs, a PVC left out cannot stop the restore. It warns about:
  - owners on NFS;
  - what the files path loses;
  - CRDs whose operators are not part of the restore;
  - priority, runtime and Ingress classes the target lacks;
  - pods pinned to nodes of the old cluster;
  - Ingress hosts whose DNS still points to the old cluster.
- **Data paths, chosen per volume:**
  - **As a block volume:** when the target class's driver has a VolumeSnapshotClass (the one marked default, else the only one). This is the way described above, with the target's own snapshot class.
  - **As files:** for any other class, for example NFS (nfs-subdir) or local-path.
    1. A Filesystem PVC of that class is made in `backdafuckup-system`.
    2. A mover pod on it receives the files of the volume, which the server reads from the image's file system. Only ext and XFS can be read. Owners, modes and times come along; the root folder of the volume gets those of the backup.
    3. The volume is handed over to the restored PVC: its PV keeps `Retain` while the work PVC is deleted, is reserved for the restored PVC, and gets its reclaim policy back once bound.

    What the files path loses: hard links become copies, sparse files are written in full, extended attributes and ACLs stay behind. On an NFS export that maps root to nobody (`root_squash`), owners cannot be set. The session then notes that once, and the files belong to the export's user.
  - **Volumes backed up file by file** always go back this way, into the same cluster too, from their file tree: a new volume of the (mapped) class, of the PVC's size or larger when the files need more. FIFOs and device files are left out with a warning. A shared access mode the class refuses (local-path and ReadWriteMany) makes the volume ReadWriteOnce, with a warning.
- **Left out in another cluster:**
  - finalizers;
  - what the source cluster's platforms made, and the labels and annotations they set for themselves (see [Platforms](#platforms)): for example Rancher's project RoleBindings, project fields and App records of Helm releases (Rancher makes them again from the restored release Secrets);
  - objects of an API a platform installs, when the target lacks it (named in the preview and the log);
  - a Service's `loadBalancerIP` and `externalIPs`;
  - static PVs, for example of an NFS export. Their PVCs get new volumes, because both clusters would otherwise share the data.
- **StorageClasses** of the backup are not created in another cluster.
- **The mover's pull secret** is created in the target as for a backup.

**Whole cluster from this run** (on a restore point *Cluster-scoped objects*):
- **What:** the run's cluster-scoped objects, then the namespaces you choose (all by default), into the cluster backed up or another one, with the StorageClass map. Each namespace is previewed as above.
- **Order:**
  1. The account's right to bind and escalate roles is checked first, with a SelfSubjectAccessReview. Without it, apply the current setup manifest.
  2. CRDs, waited for until they are established.
  3. ClusterRoles (aggregated ones without their rules, which the cluster fills in), ClusterRoleBindings, the classes, then the CRDs' cluster-scoped objects.
  4. Each namespace as a task of its own.
- **Not created:**
  - objects that exist (unless you replace them);
  - a StorageClass the map replaces;
  - a second default StorageClass, IngressClass or VolumeSnapshotClass, or a second global default PriorityClass;
  - VolumeSnapshotClasses, when the target does not serve the snapshot API (its volumes then come back as files);
  - webhook configurations: with a stale CA and `failurePolicy: Fail` they would block the whole cluster. They are listed with the services they call; their operators make them again once their namespaces are back.
- **A namespace whose backup failed in the run** comes from its newest older restore point, with a warning.
- **When the cluster-scoped step fails** (no right to bind roles, an unreadable restore point, the cluster out of reach), the namespaces are not restored. Objects that fail on their own are warnings: the namespaces follow, and the session ends as *Warning* at least.

**Objects: compare and pick:**
- **Compare:** the restore point against the live namespace. Each object is *same*, *changed*, *deleted since* or *new since*. The deployment revision annotation and a PVC's `volumeName` do not count as changes.
- **Show:** an object as stored and as it is now. Secrets show their keys only.
- **Restore:** the picked objects exactly as stored, without what they need. Existing ones are replaced on request. PVCs with data come back only when they do not exist; otherwise use *Single PVCs*.

**Files and folders of a PVC:**
- The file browser reads the PVC's image: ext4 or XFS on the whole device. A volume backed up file by file is browsed from its file tree, whatever its file system was. The ZIP download works as for VMs.
- **A pod volume** (no PVC): *Into a PVC of the namespace (mover pod)* writes its files into a PVC you name, into a folder you choose; or download them, or copy them onto a share.
- **Back into the PVC** (the default target) writes into the live volume while the workload keeps running:
  - **The mover pod:** a mover pod in the PVC's own namespace mounts it as a file system. It runs on the node of the pods that use the PVC, tolerating that node's taints; for ReadWriteMany it runs anywhere.
  - **Target:** the original location or another folder in the PVC. Existing files are replaced, or kept with `RESTORED-<name>` copies next to them. Owner and group come from the backup, or from the folder each item goes into.
  - **How files are written:** as by the SSH restore script into Linux VMs. Each file is written under a hidden temporary name, flushed, given its owner, mode and times, and then renamed over the old one. Links come after the files and folder times last. Nothing is written through a symbolic link or outside the volume. Each item that fails is listed in the session log.
  - **Privileges:** the pod runs as root with `CHOWN`, `DAC_OVERRIDE`, `FOWNER` and `FSETID`, which the Pod Security level "baseline" allows.
  - **Refused before anything is created**, with the ZIP download as the alternative:
    - a namespace that enforces "restricted";
    - a block PVC;
    - a ReadWriteOncePod PVC that is in use.
  - **Modes come from the backup.** The kubelet applies `fsGroup` only when it mounts a volume, not to files written later.
  - **SELinux:** nodes with per-pod MCS labels would deny the second pod access to the volume.

### Cleaning up

**Labels and ledger:**
- Every object backdafuckup creates in a cluster carries `app.kubernetes.io/managed-by: backdafuckup` and `backdafuckup.io/run`: snapshots and their contents, PVCs, pods and Secrets.
- These objects and the workloads it scales go into the artifact ledger.
- They are removed when the session ends, also after a failure. What a crash leaves behind is removed at the server's start and retried every 10 minutes (`bdfu_artifacts_pending`).

**To check a cluster:**
```sh
kubectl get volumesnapshot,volumesnapshotcontent -A -l app.kubernetes.io/managed-by=backdafuckup
kubectl get pv -l backdafuckup.io/shadow-of
kubectl -n backdafuckup-system get pvc,pods,secrets
```
Only `backdafuckup-token` and, in *Create* mode, the pull secret `backdafuckup-registry` stay. Do not delete the others by hand while a session runs. The node agent's namespace `backdafuckup-node` holds only its DaemonSet; it creates nothing during a backup.

### Limits

- **Volumes go into another cluster's StorageClass without snapshots only as files**, from ext or XFS, or from a volume backed up file by file. Any other file system needs a target class with snapshots.
- **Webhook configurations and APIServices are never restored**; the operators that own them make them again.
- **Namespaces are chosen by name or by labels**, one selector per job, or as the whole cluster with exclude patterns.
- **No changed block tracking and no group snapshots** on vanilla vSphere CSI.
- **File by file:** no extended attributes or ACLs; restores write hard links as copies and sparse files in full. Volumes read file by file are not one point in time (use hooks).
- **Not read:** a pod's hostPath volumes, block-mode PVCs without snapshots, CSI volumes without snapshots that no running pod has mounted, and what containers write into their own file systems (named in the log, with sizes when there are usage numbers).
- **GitOps:** Fleet or Argo CD may set restored objects back to the state in Git. Restore those from Git, and use backdafuckup for the data and for objects made by hand.

### Troubleshooting

| Message | Cause | What to do |
|---|---|---|
| `TooManyRequests` … "storage is (re)initializing" | The API server restarts its watch cache. | backdafuckup retries 429 and 503 up to 5 times and follows `Retry-After`. If it persists, check the API servers. |
| "403 Forbidden: the ServiceAccount lacks a permission (apply the current setup manifest)" | The cluster has an older manifest, or one without the restore role. | Apply the current manifest from the console. |
| Manifests from before this version | Their backup role grants `get` on `*/*`, which includes `nodes/proxy`, `pods/proxy` and `services/proxy`. Nothing in backdafuckup uses them. | Apply the current setup manifest; `kubectl auth can-i get nodes --subresource=proxy --as=system:serviceaccount:backdafuckup-system:backdafuckup` then answers `no` (`nodes/proxy` would ask for a node named proxy). |
| "The mover pod … cannot start (ImagePullBackOff)" | The image is not in the registry, or the nodes may not pull it. | *Mover image → Push*; check the pull secret mode. |
| "The mover for … did not connect to https://…:9555/… within … minutes" | The pod was not scheduled, its volume was not attached, or it cannot reach the server. | Check the server address under *Guest agents → Settings* and the firewall from the pod network to TCP 9555; see the pod's events. |
| "The certificate of the backup server … is not trusted" (in the mover's log) | The server certificate is from your own CA. | Set `Agent:ServerPins`. |
| "The snapshot … was not ready to use after 10 minutes" | The CSI snapshotter cannot create the snapshot (limit reached, storage, class). | Check the VolumeSnapshot's events and the `csi-snapshotter` log. On vSphere, check the volume's snapshot count. |
| "The namespace … enforces the Pod Security level "restricted"" | File restore into a PVC of such a namespace. | Download the files as ZIP, or allow "baseline" for the namespace during the restore. |
| "The PVC … is ReadWriteOncePod and used by …" | No second pod may mount the PVC. | Scale the workload to 0 for the restore, or download the files. |
| "PVC …: the StorageClass … does not exist in cluster … (it has …)" | The target lacks the class of a backed-up PVC (another cluster). | Map the class to one the target has; the preview shows them. |
| "… restored, but owners are not kept: the volume does not let the mover give files to other users" | The target volume is on an NFS export with `root_squash`, or the like. | Allow root on the export for the restore, or fix the owners afterwards; the files are there. |
| "The account may not escalate ClusterRoles in cluster …" | The cluster has a setup manifest from before the cluster restore. | Apply the current setup manifest (its restore role has `bind` and `escalate`). |
| "PVC …: objects only, not its data – no VolumeSnapshotClass for the CSI driver …" | The driver has no snapshot class, and no node agent reads the volume. | Add a VolumeSnapshotClass for the driver, or install the node agent; it reads the volume while a running pod has it mounted. |
| "Pod volumes asked for, not backed up: … needs the node agent" | A pod's `backup.velero.io/backup-volumes`, or the job's switch, asks for volumes, and the cluster has no node agent (or none on that node). | Install the node agent, or remove the annotation or the switch. |
| "The node agent backdafuckup-node/… on node … cannot be reached by exec: … 403" | The setup manifest predates the node agent: exec over a WebSocket needs `get` on `pods/exec`. | Apply the current setup manifest. |
| "… does not exist (the pod runs elsewhere, or was replaced)" (node agent) | The pod moved or restarted between the plan and the read; its volume folder is gone. | Run the backup again. |
| Node agent log: its own pod's folder is missing | The kubelet directory of the cluster's platform is not where the kubelet keeps its pods. | Check the cluster's platform (*Platform*); set it by hand if it is not recognised. |
| "The kubelet … cannot be reached, or its certificate is neither signed by the cluster CA for … nor its own …" | The kubelet's serving certificate is from another CA, and its own certificate file is not in the kubelet directory. | No kubelet numbers then; reads still work. Usage numbers can come from Prometheus instead. |
| "Usage numbers of …: …" (warning) | The Prometheus query failed, or the node agent's statistics did. | *Usage numbers → Test* names each query's result; check the URL, sign-in, CA or pin, and the label filter. |
| "The agent of cluster … is not connected to this server" | The agent pod is not running, or cannot reach the server. | Check `kubectl -n backdafuckup-system logs deploy/backdafuckup-agent`: it names the server address and the error (certificate, connection). |
| "Cannot connect to the backup server … 401" (in the agent's log) | The connect token is not the cluster's current one (the cluster was added again or switched). | Apply the current setup manifest with the agent. |
| "the agent cannot reach the API server …" (server log) | The agent cannot open a TCP connection to `KUBERNETES_SERVICE_HOST`. | Check network policies in `backdafuckup-system`. |

## Tape libraries

backdafuckup drives tape libraries and standalone drives itself, with the SCSI commands of the public standards (SPC, SSC, SMC). No vendor driver or tool is needed.

### Attach the devices

- **Linux:** the server talks to the devices through `/dev/sg*` (SCSI generic), never through `/dev/st*`, which rewinds the tape when it is closed. The service user needs the group `tape`; the unit file sets `SupplementaryGroups=tape`. No root is needed. Log in to iSCSI targets with `iscsiadm`.
- **Windows:** the service (LocalSystem) sends SCSI pass-through commands. When a driver claims the device (`\\.\Tape0`, `\\.\Changer0`), it goes through that driver, otherwise through the adapter; no vendor driver is needed. Log in to iSCSI targets with the Microsoft iSCSI initiator (`New-IscsiTargetPortal`, `Connect-IscsiTarget`).
- Devices are known by their **serial number**, not by their device name. When a re-login or a reboot renumbers them, they are found again.
- A device can be open in one program only. Stop other tools that hold it (`mtx`, `tapeinfo`, other backup software); the error then says that the device is open elsewhere.

### Tape agents (libraries on another host)

A tape agent runs on a Linux host whose drives and changers the backup server cannot reach itself, e.g. a library on SAS or Fibre Channel of another server. It forwards their SCSI commands; everything else stays on the server, and the library works like one attached to the server.

1. **Add it** under *Tape → Tape agents* (`POST /api/tape/agents`). This needs the server address under *Guest Agents → Settings*. The console shows its settings file `agent.env` **once**: the server address, the agent's id, its connect token and the SHA-256 of the server's public key. The agent trusts exactly that key.
2. **Install it** on the host. `scripts/build-tape-agent.sh` builds one self-contained file with its systemd unit (`deploy/linux/backdafuckup-tape-agent.service`):
   ```sh
   useradd --system --no-create-home --shell /usr/sbin/nologin backdafuckup-tape
   install -D -m 755 backdafuckup-tape-agent /opt/backdafuckup-tape-agent/backdafuckup-tape-agent
   install -D -m 600 agent.env /etc/backdafuckup-tape-agent/agent.env
   install -m 644 backdafuckup-tape-agent.service /etc/systemd/system/
   systemctl daemon-reload && systemctl enable --now backdafuckup-tape-agent
   ```
   The service runs as its own user in the group `tape` and reaches no device but `/dev/sg*`. `backdafuckup-tape-agent devices` lists what it would report.
3. **Add the library** with the agent as host. The agent connects out to the server (port 9555), so no port has to be open on its host.

The agent shows *Online* while it is connected. When it is gone, actions of its libraries fail with a message that says since when and from where it was last seen; it reconnects by itself. *New connect token* disconnects it until its `agent.env` has the new token. The gauge `bdfu_tape_agent_connected{agent}` is 0 while an agent is gone.

**Speed.** Every SCSI command crosses the network to the agent. So that the drive does not wait for each answer, the server sends writes ahead without waiting, and reads blocks ahead when it brings copies back: up to `Tape:PipelineMiB` (32 MiB) per drive. The agent runs a drive's commands strictly in the order they came; after a command that does not end GOOD (a filemark, the end of data, early warning, an error) it runs none of the commands sent ahead behind it, and the server sends them again once it has seen the answer. Agents and servers of different versions work together (the agent's protocol, 1 or 2): an agent of protocol 1 gets every command on its own, as before. Update agents with the server to get the speed. `Tape:PipelineMiB` 0 turns this off.

### Through a backup proxy

A library attached to a machine that is a backup proxy already (a physical Windows server with FC or SAS to the library, or a Linux proxy) is served by the proxy agent itself; no tape agent is installed there.

- **Tape on:** *Backup Infrastructure → Backup Proxies*, the tape button of the proxy (Administrators). It is **off by default**; until it is on, the agent opens no tape channel and touches no tape device. On, the agent opens its tape channel (the tape agent protocol over the proxy's own key) and the proxy is a tape host named *proxy <name>* (host id `proxy:<proxy id>`) under *Tape → Add library*.
- **Nothing is opened before a scan:** the channel reports no devices when it connects; the drives and changers are listed only when the host is scanned, and opened only by a scan or a library that uses them. A device that another program holds (another backup product's tape service) is listed without serial and cannot be used at the same time: give backdafuckup its own drives and changer (a library partition) on a machine that serves another product too.
- **Tape off** is refused while libraries use the proxy (remove them first); the channel closes then. The agent follows tape on or off after each reconnect. An agent from before this version shows no *Tape-capable* chip and takes tape on with its next self-update.
- **Windows:** the agent service (LocalSystem) sends SCSI pass-through, as the server does (*Attach the devices*). **Linux:** the agent (root) uses `/dev/sg*`.
- **An iSCSI library** (a virtual tape library, an iSCSI bridge) on a Linux proxy: with tape on, *iSCSI tape library* (network icon) on the proxy's row lists the targets a portal publishes for the proxy (`POST /api/proxies/{id}/tape/iscsi/discover`). Choose the library's changer and drives, *Show commands*, then *Connect* (`…/tape/iscsi/connect`, `dryRun` first): the agent sets `node.startup automatic` for exactly these targets, logs in, and enables open-iscsi's boot service if it is off (through `systemd-run`); the targets come back after a reboot. Then scan the proxy under *Tape → Add library*. *Disconnect* (`…/tape/iscsi/disconnect`) sets them back to manual and logs out; it is refused while the server has tape devices of the proxy open. Let only this proxy's initiator log in to the library's targets. On Windows, connect the targets as favorites in the iSCSI initiator instead.
- **Speed:** as with a tape agent, the data of restore points in this server's repositories goes through the network to the proxy.
- **Repository and library on the same proxy:** a tape job writes the chunks of a restore point in a repository on that proxy to its drive **on the proxy**: the proxy reads them from its disk and writes the archive files itself, with the media pool's block size and encryption (the set's software key reaches the proxy over the server's TLS connection only for the job; hardware encryption is set in the drive as usual). The server keeps everything else: it chooses, loads and labels the tapes, changes them when one is full, writes the restore-point files and keeps the catalog. The session log says *The proxy that holds the repository wrote its chunks to the drive itself*. Restore points in other repositories (this server's, another proxy's) go through this server as before. Bringing copies back from tape still reads through this server.

### Add a library

1. **Scan** a host, this server or a tape agent (*Tape → Add library*; `POST /api/tape/hosts/{host}/scan`, `local` for this server). It lists the changers with their drive elements, the drives, and devices it could not ask.
2. **Check the drives.** A changer that names its drives (DVCID) maps them itself (*dvcid*). For one that does not, the drives are assigned in serial order and marked *order*: check and correct the mapping.
3. **Name it** (`POST /api/tape/libraries`). The first inventory runs at once.

A **standalone drive** is added the same way, as one drive without a changer. Its cartridges are put in and taken out by hand; an inventory asks the drive which cartridge it holds (by the barcode in the cartridge memory). Jobs on it ask for cartridges, see [Standalone drives](#standalone-drives).

### Cartridges

- Known by their **barcode**, of any length. Until a cartridge has been in a drive, its kind comes from the barcode: `CLN…` and `…CU` are cleaning cartridges, the LTO WORM media ids `LT` to `LZ` WORM. After a load, the cartridge memory decides.
- **Location:** slot, mail slot, drive, or *offline* (not in the library at the last inventory). The slot a cartridge was in is its home slot; unload and import put it back there when it is free.
- **Inventory** (`POST /api/tape/libraries/{id}/inventory`) reads where every cartridge is, in seconds. **Scan** lets the robot check every element first (minutes on a large library), e.g. after the door was open.
- A cartridge without a readable barcode label is moved but not tracked; the inventory names its slot.

### Library actions

Load, unload, import, export and scan run as **tape sessions** (*Sessions*, type *Tape*) with a log (`POST /api/tape/libraries/{id}/actions`):

- **Load** takes a free, empty drive unless one is chosen; a cartridge in that drive goes back to its slot first. The session waits until the drive is ready. **A new LTO-9 cartridge is calibrated on its first load, which takes up to 2 hours.** Cleaning cartridges are not loaded for data.
- **Unload** rewinds, ejects and puts the cartridge back into its home slot.
- **Export** moves a cartridge into a free mail slot. **Import** moves every cartridge from the mail slots into a slot (its home slot if free). The mail slots are looked into every 30 seconds; the library then shows how many cartridges wait there.
- **One thing at a time:** a drive and the robot serve one action at a time. Others wait in order, and the console shows who holds the drive and who waits.
- **Errors** name the device, its serial, the host and the device path, e.g. "MOVE MEDIUM on the changer of Lab (serial … on this server, /dev/sg1) failed: …". A device that cannot be reached answers the API with 502.

| Setting | Default | |
|---|---|---|
| `Tape:MailSlotPoll` | `00:00:30` | How often the mail slots are looked into; `00:00:00` turns it off. |
| `Tape:LoadTimeout` | `02:30:00` | How long a load may wait for the drive. |
| `Tape:ReadyPoll` | `00:00:02` | How often a loading drive is asked. |
| `Tape:OperatorPoll` | `00:00:10` | How often a session waiting for a cartridge in a standalone drive asks the drive. |
| `Tape:OperatorTimeout` | `12:00:00` | How long such a session waits before it fails. |
| `Tape:CacheDirectory` | `tape/cache` in the data directory | Where a direct VM restore from tape keeps the chunks it reads. |
| `Tape:PipelineMiB` | `32` | How much a drive behind a tape agent keeps in flight (writes sent ahead, blocks read ahead); 0 sends every command on its own. |

The lab VTL (`deploy/vtl`, Holo VTL) behaves like an HPE MSL6480 with LTO-9 drives; its README lists what it does differently from a real library.

### Media pools and sets

A **media pool** is the tapes of one library used for one purpose (*Tape → Media pools*):

- **Sets.** Copies go into the pool's open **media set**. Chunks are written once per set, so a restore needs tapes of one set only. A new set starts by the pool's rule: every run, daily, weekly (the default; weeks begin on Monday), monthly, or never. The old set then closes.
- **Retention.** A closed set is kept for the pool's days, then it **expires**: its tapes are labelled again when the pool needs tapes. WORM tapes are never reused.
- **Tapes.** A run appends to the set's last tape while it has room. Then it takes an expired tape of the pool, a free one, a blank one, or one it has not read yet. A tape with other data (not backdafuckup's, or another pool's set that has not expired) is never written to. New tapes are labelled on first use. A tape left in another drive is taken from there when no session uses that drive; a tape in a drive that another session holds is left alone.
- **WORM only.** The pool takes only WORM cartridges.
- **Block size.** 256 KiB by default, which reads back on every host and through iSCSI.
- **The end of a tape.** A file is started only where it fits, with a reserve before the end (`Tape:ReserveMiB`, 128 MiB, or 0.25 % of a larger cartridge). An archive stops at the reserve or at the drive's early warning and goes on on the next tape. A file cut off by the end of the tape is written again on the next one.

### Encryption and keys

- **By the server** (*Software*): AES-256-GCM per record. Chunk ids, file names, manifests and VM names are encrypted; tape labels and file headers stay readable.
- **By the drive** (*Hardware*, LTO, application-managed encryption): the drive encrypts; the MSL6480 must be set to application-managed encryption.
- **Keys.** A key comes from a **passphrase** (*Tape → Media pools → Keys*), which is never stored. The server keeps only the derived key (Argon2id, protected with its key ring) and shows its fingerprint, e.g. `3F2A-91C0-7B11-02DE`. Every set gets its own key from it, and every tape's label names the fingerprint.
- **Key file.** Download the key file once, right after creating the key, and keep it apart from the tapes. Without the passphrase or the key file, encrypted tapes cannot be read, not even by backdafuckup. A key cannot be removed while a pool or a kept set uses it.
- **Existing keys** (tapes of another server, a lost database): *Existing key* with the key file's content, or with the passphrase once a tape's label has been read here (the label says how the key was made).

### Tape jobs

A tape job copies restore points of backup jobs into a pool (*Tape → Tape jobs*; `POST /api/tape/jobs`):

- **What:** the newest restore point of each VM that the open set does not have yet (the default), or every new one.
- **When:** on demand (*Run now*), on a schedule, and/or after a backup job succeeded.
- **SQL Server backups** (*Include SQL Server backups*, on by default): the log and full backups of every VM whose restore points are in the set, from the oldest of those restore points on. Each run adds the newer logs, so a point-in-time restore from tape reaches up to the last run.
- **One copy at a time.** Each copy is written as archives with the chunks the set lacks, then a restore-point file with its indexes and where all its chunks are. A synchronizing filemark commits it before the database records it. The set's catalog is written at the end of every run and before every tape change.
- **Repository contents.** The restore points are read from the repository's pack files in storage order, without decompressing them. Pack files keep the drive streaming.
- **Logs.** The log names each tape, its number in the set, and how much was new. Each restore point is a task of the session, its progress the share of its new data written; the SQL Server backups are one task.

### Bring a copy back

*Tape → On tape → Bring back…* (`POST /api/tape/copies/{id}/restore`) reads the copy into a repository with the same block size. It loads the tapes it needs in order and reads only the needed parts of each file. The copy becomes a restore point of its own, named *Imported from tape*, that belongs to no job: job retention never deletes it. From there it is restored like any other (VM, files, SQL Server, Active Directory). The VM's SQL Server backups on tape from that restore point on come back with it, for point-in-time restores. The tapes it needs must be in the library; offline ones are named. The session's task *<VM> from tape* shows how much of the copy has been read; a direct VM restore adds the VM's own task after it.

### Restore a VM directly from tape

*Tape → On tape → Restore VM…* opens the usual restore wizard for the copy (`GET /api/tape/copies/{id}/restore-point`, `POST /api/tape/copies/{id}/restore-vm`):

- The server reads only that restore point's chunks into a **cache** on its own disk (`Tape:CacheDirectory`, by default `tape/cache` in the data directory), then frees the drive and restores the VM from the cache to the pool, as from a repository: original or alternate location, storage and networks, with memory.
- The cache needs the copy's size plus 5 %; with less free space the session fails at once and says so. The cache is deleted at the end, and at the next start after a crash.
- Nothing is added to a repository. To keep the restore point, or for Kubernetes namespaces and clusters, bring the copy back instead.

### Standalone drives

A pool can use a standalone drive. Jobs and restores then ask a person for each cartridge:

- **The request** shows on every page of the console (*Tape: Insert …*) and in the session's log, until the right cartridge is in the drive (`GET /api/tape/requests`). After 30 minutes the alert *BackdafuckupTapeOperatorWaiting* fires; after `Tape:OperatorTimeout` the session fails.
- **Writing** asks for the set's last tape by name while it has room, otherwise for a blank, free or expired cartridge. A cartridge that does not fit is ejected, and the request says why: a tape of another set that is kept, other data, the wrong kind (WORM or not).
- **Names.** A new tape gets a name such as `Weekly-3F2A91-2` (pool, set, number in the set). The name is in its label and its cartridge memory, and the log says to **write it on the cartridge**. Cartridges are told apart by the serial number in their memory.
- **When it is full,** or the run ends, the drive ejects the tape: take it out.
- **Bringing a copy back** asks for each tape it needs by name, in order. A wrong one is ejected and named.

### A lost database: rebuild the catalog from the tapes

The tapes describe themselves, so a new server (or one whose database was restored from an older state) gets its tape catalog back from them:

1. **Keys first,** for encrypted sets: *Tape → Media pools → Keys → Existing key*, with its key file (paste its content) or its passphrase. A passphrase works once the tapes' labels have been read here (step 3 reads them; add the key, then run step 3 again).
2. **The library:** add it again (*Add library*) and put the tapes in; the inventory finds them.
3. **Rebuild the catalog** (the library's menu; `POST /api/tape/libraries/{id}/actions` with `rebuild`). A tape session reads the label of every tape the catalog does not know, then for each set it does not know the newest catalog on the set's highest tape in the library, and the copies written after that catalog.
4. **What comes back:** the pool (under its own id; created with default rules if it is gone: check when it starts new sets and how long it keeps them), the set (closed, kept for the pool's retention from now), its tapes (those not in the library as *offline*), and its copies under *On tape*. Tape jobs are not on tape: create them again.

A set whose highest tape is not in the library comes back as far as the tapes there know it; import the others and rebuild again. A set encrypted with a key this server does not have is named in the log with the key's fingerprint. For a standalone drive, read the tapes with `bdfu-tape-recover`.

### Without the server: bdfu-tape-recover

The format on tape is documented in [tape-format.md](tape-format.md). `bdfu-tape-recover` (`scripts/build-tape-recover.sh` builds it for Linux and Windows, one file each) reads tapes with nothing but a drive (and a changer, if there is one):

```sh
bdfu-tape-recover devices
bdfu-tape-recover catalog --barcode BDF002L9 --passphrase-file pass.txt      # the set's tapes and copies
bdfu-tape-recover restore --copy 01a1e649 --barcode BDF002L9 --key-file key.json --to-repository /mnt/restore/repo
bdfu-tape-recover restore --copy 01a1e649 --to-images /mnt/restore/images        # raw disk images (zeros stay holes)
```

- **Catalog:** it reads the newest complete catalog of the tape it is given. Give it the set's highest tape, which has the whole set.
- **Tapes:** it loads the tapes it needs with the changer, or asks for each one by its name.
- **Key:** for encrypted sets it takes the key file, a passphrase file, `BDFU_TAPE_PASSPHRASE` or a prompt, and checks the key against the fingerprint on the tape.
- **Repository:** a repository directory it wrote can be added in the console like any other; its restore points come with it.

## Users, roles and audit

Every user has one of four roles. Each includes the rights of the one before:

| Role | May |
|---|---|
| **Read-only** | See jobs, sessions and their logs, restore points, inventory, infrastructure, the SQL and tape catalogs, instant recoveries, metrics and the live updates. Not secrets, and no restored data: no file browsing or downloads, no directory objects, no Kubernetes objects. |
| **Restore operator** | Plus every kind of restore: whole VMs, namespaces, clusters, computers as VMs, files (browse, download, restore), SQL Server (restore, publish, export, download), Active Directory objects, from tape, instant recovery (start, migrate, stop). Stops restore sessions of any kind (not backups). |
| **Operator** | Plus running things: start jobs and tape jobs, enable or pause jobs, stop any session, verify restore points, rescans and tests, tape library actions and media states. |
| **Administrator** | Plus every change: jobs, connections, repositories, credentials, proxies, agents, storage systems, tape setup, settings, users, the shared home layout, deleting restore points, and reading secrets (the agent enrollment secret and setup package, the Kubernetes setup manifest). |

- **Deny by default:** the server gives each endpoint its minimum role from one list (`Security/EndpointRoles.cs`); an endpoint not on it is for administrators only. A refused request gets 403 with the reason, e.g. "Your role Read-only does not allow POST /api/jobs/{id:guid}/run; it needs Operator."
- **API tokens** act with their user's current role: a Read-only user's token reads, but cannot run a job.
- **The console** shows the role next to the user name and greys out what the role does not allow, with a tooltip naming the role it needs.
- **Existing users** stay Administrators: before roles every user could do everything.

**Users** (*Administration → Users & Roles*, Administrators only):
- **Add** a local user with a user name, an optional display name, a password (12 characters at least) and a role. The list shows each user's role, where they sign in, their last sign-in and whether they are locked.
- **Role:** one per user, changed in the list. API tokens act with the new role at once; open console sessions within a minute.
- **Set a new password** for a local user (it also ends a lockout after failed sign-ins), **Lock** (no sign-in, cookies and API tokens stop working) and **Unlock**, **Delete** (with the user's API tokens; not yourself).
- **The last local Administrator** that can sign in cannot get another role, be locked or be deleted: it is the way in when a directory or identity provider is down.
- **Your own password:** click your name in the top bar (*Your account*). Your other sign-ins end.
- **All administrators lost:** on the server host, `backdafuckup reset-admin <name>` (Linux: `sudo -u backdafuckup /opt/backdafuckup/backdafuckup reset-admin <name>`; Windows: `backdafuckup.exe reset-admin <name>` in the installation folder, as an administrator) creates that local user or resets it, unlocks it and makes it an Administrator; it prints the new password once and ends. It needs the server's configuration, like the setup token.

**Sign-in through Active Directory** (*Administration → Settings → Active Directory sign-in*, Administrators only; *Users & Roles* is for the users and their permissions only):
- **How it works:** directory accounts sign in on the normal sign-in page with their Windows password, as `user`, `user@domain` or `DOMAIN\user` (a name that is a local user's still signs in locally). The server binds as the user to a domain controller, which checks the password; nothing is stored. The user is created at the first sign-in (source *Active Directory*, found again by its objectGUID, named by its UPN) and its role is set again at every sign-in.
- **Encryption:** LDAPS (636) or StartTLS (389), never plain. The server checks the DC's certificate itself (the same on Windows and Linux, without libldap): trusted when its issuer is in the server host's trust store and its name fits the DC's name as entered, or accepted when its public key is pinned. *Test* shows each DC's certificate with the SHA-256 of its key and offers *Pin this key*; compare it on the DC first (`certutil -store My`, or `openssl s_client -connect <dc>:636 | openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | sha256sum`).
- **Domain controllers:** tried in the order given (host or host:port; empty: the domain name), 5 s each to connect; when none answers, the sign-in says why for each. A wrong password is never tried at a second DC.
- **Roles:** one group (its distinguished name) per role; nested groups count (LDAP_MATCHING_RULE_IN_CHAIN), the highest role wins. A user in none of them is refused ("not in any backdafuckup group of the directory"), and so is a disabled, locked or expired account (the reason is shown). *Roles on object groups* give a directory group a role on an object group, as for the identity provider; such a group alone signs in without a global role.
- **Lookup account** (a Windows credential, optional but recommended): every 15 minutes the server re-reads each directory user with it. A user gone from the directory, disabled, or in none of the groups any more loses its roles at once (its console session ends within a minute, its API tokens act with no role); others get the roles their groups give now. Each change is in the audit log (`users.directory-recheck`). Without a lookup account directory users get no API tokens, and their console session ends 12 hours after the sign-in.
- **Limits on attempts:** more than ten failed sign-ins for one user name within 15 minutes and that name waits; per client address `Auth:LoginsPerMinutePerAddress` (default 30) sign-in requests a minute. The directory's own lockout applies besides.
- **The DC's certificate:** with an enterprise CA the DCs have suitable certificates already. Without one, a DC takes a certificate for LDAPS only if it has the Server Authentication purpose, the DC's FQDN, and an issuer the DC itself trusts (a self-signed one must also be in the DC's *Trusted Root* store); after adding it, `renewServerCertificate` on the rootDSE (as SYSTEM) or a restart of the AD DS service makes the DC use it.

**Object groups and roles on them** (*Users & Roles → Object groups*, Administrators only): a role that holds on some VMs, computers and SQL instances only, next to the user's role: Read-only, Restore operator, Operator or SQL publisher.
- **A group** has a name, members chosen by hand (a VM or computer, or one SQL instance on it: "dev-sql01, instance SQLEXPRESS only") and rules that match the inventory: *Name matches* (`dev-sql-*`, with `*` and `?`, ignoring case), *XCP-ng tag* (the VM's tags as Xen Orchestra shows them), *vSphere folder* (a path such as `Datacenter/vm/dev`, with its subfolders), *Every VM of a connection*, *Every computer*. An object is in the group if a member names it or a rule matches it; a VM without a single instance named counts with all its instances.
- **The inventory** is the one the Infrastructure page shows (refreshed by *Rescan*). *Preview* rescans the connections first and lists what the group holds now and why; a check that does not find a VM rescans too (at most every two minutes), so a VM tagged a moment ago counts.
- **Roles on a group:** in the user list, *Give a role on a group* (row menu); the chips in *On groups* show them, and closing one takes it away. A group with roles on it (or an identity provider value on it) cannot be deleted. Changes end the user's open console sessions within a minute, like a role change.
- **From the identity provider:** under *Settings → Identity provider sign-in → Roles on object groups*, a claim value gives a role on a group (e.g. `backdafuckup.SqlPublisher` → SQL publisher on dev-sql). At each sign-in the user gets the roles their values give and loses the ones from values they no longer have; roles an administrator gave stay as they are. Such a value alone is enough to sign in, without a global role (see *SQL only* below). In the user list these roles carry the provider's name (or *Active Directory*) and cannot be taken away there: change the assignment at the provider or the group membership in the directory.

**Read-only, Restore operator and Operator on a group** (e.g. a team that restores and runs the backups of its own VMs): the role holds on the group's VMs and computers only. It adds to the global role: a Read-only user with *Restore operator on web-vms* sees everything and restores the VMs of web-vms. Without a global role the user sees only the group's objects. *Administrator* is given globally only.
- **What they see** without a global role: the restore points of the group's VMs and computers (*Backups & Restore*), the jobs that hold one of them (listing only those; "and 2 more" counts the others), the sessions of those jobs and of restores of them (in a job of several teams only the tasks and log lines of their own VMs; such a session shows no live updates), their instant recoveries, the SQL databases of their VMs, the pools and vCenters their VMs are in (hosts, storage and networks as restore targets, of the VMs only theirs). The menu shows just that; *Home*, the infrastructure pages and `/metrics` are for global roles.
- **Restore operator on a group:**
  - restores a VM of the group over itself, or as a new VM into the pool or vCenter it was backed up from;
  - restores its files back into a VM or computer of the group through its agent, or downloads them (not to a share or over SSH);
  - restores and publishes SQL Server databases from and onto the group's VMs;
  - opens directory backups when both the backed-up and the live DC are in its groups;
  - runs instant recoveries of the group's VMs in their pool or vCenter, and migrates or stops its own and those of the group's VMs;
  - stops restores of the group's VMs and its own.
  
  Not: computers as VMs (they go into a pool of one's choice), Kubernetes, restores from tape.
- **Operator on a group:** also runs, pauses and resumes a job and stops its backups, **if every object of the job is in the user's groups** ("Your role Operator on the group web-vms does not reach this: to run the job Mixed needs it on a group that holds every object involved."); verifies restore points of the group's VMs. Jobs themselves are changed by administrators.
- **Members for one SQL instance** count for SQL publishing only; for these roles a VM counts when it is a member (without an instance) or a rule matches it. A VM restored over its original (it gets a new id) stays in the groups of the one it replaced.
- **API tokens** act the same. Refusals name the role and the group ("… does not reach this: to restore ops-db01 needs it on a group that holds every object involved.").

**SQL publisher** (a role on groups, e.g. for developers): publishes SQL Server databases onto test instances themselves, and nothing else changes. Restore operator and Operator on a group publish onto the group's instances too.
- **What they see:** with a global role, what that role sees. Without one (role *None (roles on groups only)*, or signed in through a provider value that only gives the role on a group) only the **SQL area**: the SQL Server databases with all their restore points, their own sessions (list, details, log, live updates), the agents of their groups' VMs, the names of the accounts to connect with, their API tokens and *About*. The menu shows just that and *Home* leads to *SQL Server databases*; everything else is refused ("Roles on object groups alone do not allow GET /api/proxies; it needs Read-only.") or, for lists open to roles on groups (jobs, restore points), empty.
- **May:** **publish** a database from any restore point, as a new database, onto an instance of its groups; **unpublish** its own publishes (*SQL Server databases → My publishes*, or on the session); **export a .bak** (staged on an instance of its groups) and download its own exports and the full backups of the catalog.
- **May not:** restore (a publish never overwrites; a restore is refused with 403), publish onto an instance outside its groups ("Your role SQL publisher allows publishing to the instances of the group dev-sql; SQL01, instance PROD is in none of them."), stop other sessions, browse files of a restore point.
- **The console:** the publish and export dialogs offer the VMs of the user's groups only, and *Connect* lists only the instances it may use. The session checks the target again when it starts.
- **API tokens** of a publisher act the same. Every publish, export and download is in the audit log.
- **For many developers:** give the role through the identity provider (above), e.g. an Entra ID app role `backdafuckup.SqlPublisher` assigned to the developers' group; nobody has to be set up by hand after their first sign-in. With Active Directory, a directory group does the same (*Settings → Active Directory sign-in → Roles on object groups*).

**Sign-in through an identity provider** (OpenID Connect: Entra ID, Keycloak; *Administration → Settings → Identity provider sign-in*):
- **How it works:** the sign-in page shows *Sign in with …*; the provider authenticates the user (with its own MFA), the server gets a code back at `https://<server>:9555/signin-oidc` (authorization code flow with PKCE, the response posted back) and issues the console's cookie. The user is created at the first sign-in (source *identity provider*), and its role is set again at every sign-in. It has no password here; lock it in the list to keep it out.
- **Role:** from a claim of the provider's token and four values, one per role (a role without a value is not given this way). The highest matching role counts; a user with none is refused, and the sign-in page says why.
- **Entra ID:** register an application (single tenant) with the redirect URI `https://<server>:9555/signin-oidc` (platform *Web*), a client secret, and four **app roles** (e.g. `backdafuckup.ReadOnly`, `…RestoreOperator`, `…Operator`, `…Administrator`), plus one per role on a group you want to give this way (e.g. `backdafuckup.SqlPublisher`); assign users or groups to them under *Enterprise applications*. With *Assignment required* on, users without an assignment are stopped by Entra ID already (AADSTS50105). Settings here: authority `https://login.microsoftonline.com/<tenant id>/v2.0`, the application (client) id, the secret, role claim `roles`, the four app role values. App roles are better than the `groups` claim, which Entra ID leaves out for users in more than 200 groups (the sign-in then says so).
- **Keycloak:** a confidential client with standard flow, the redirect URI as above, and a *Group Membership* mapper (claim `groups`, full group path off) or client roles in a `roles` claim; authority `https://<keycloak>/realms/<realm>`.
- **Test** fetches the provider's discovery document through the server and checks that its issuer is the authority. A changed setting takes effect at the next sign-in. Only HTTPS providers are accepted.
- **API tokens** of a provider user act with the role of its last sign-in and stop working after `Auth:ExternalTokenIdleDays` (default 30) without a sign-in.

**Audit log** (*Administration → Audit Log*, Administrators only): who did what, when, from where, and whether it worked.
- **What is recorded:** every sign-in (also failed ones, with the reason: unknown user, wrong password, locked out; never the password), the setup, every request that changes something (any method but GET: jobs, connections, repositories, credentials (names only), users and roles, restores of every kind, instant recoveries, job runs, session stops, deletes, …), every GET that hands out restored data or a secret (file and database downloads, directory and Kubernetes objects, the agent setup package and enrollment secret, the Kubernetes setup manifest), every refused request (403, with the role it needed), an API token's first use per hour, and `reset-admin` on the host.
- **Each event:** time, user and their role, via what (console, `token bdfu_…`, cli), an action code from the route (`jobs.create`, `jobs.run`, `restores.create`, `auth.sign-in`, `users.update`, …), the request (`POST /api/jobs/{id:guid}/run`), the target (type, id, name where known), the result (succeeded, failed, denied) with the HTTP status, the client's address, and details a handler adds. Request bodies are never recorded.
- **The page** filters by time, user, action (a prefix such as `auth` or `jobs.run`), result and text, shows the newest first, opens a row's details, and exports the filtered view as CSV (`GET /api/audit/export.csv`).
- **Loki:** each event is also a JSON line in `logs/audit-<date>.json` next to the server log (Linux `/var/log/backdafuckup/`, Windows `%ProgramData%\backdafuckup\logs\`), one object per line with every field as a property; point a log collector at it with the labels `app="backdafuckup"`, `stream="audit"`. The same events are in the server log under the category `Backdafuckup.Audit` (event id 9000).
- **Retention:** `"Audit": { "RetentionDays": 365 }`; older events are pruned twice a day. No endpoint changes or deletes an event.

## API and API tokens

The console's API is described under *API reference* (`/api-docs`). Scripts and tools use an **API token** instead of a password:

- **Create** one under *API tokens*, signed in with your password: a name (what uses it), its access, and when it expires (30 or 90 days, a year, or never). The token (`bdfu_…`) is shown once; the server keeps only its SHA-256, so copy it then.
- **Access:** *Full API access* acts as you. *Metrics only* reads `/metrics` (Prometheus) and gets 403 everywhere else, with a message that names its scope; the API calls it scope `full` or `metrics`.
- **Use** it as `Authorization: Bearer bdfu_…`. The request acts as the token's user, with that user's rights. Requests with a token need no `X-BDFU-Request` header (that header protects the console's cookie, which a browser sends on its own; a token it never sends on its own).
- **Limits:** a token cannot create tokens. A deleted or expired token, or one whose user is locked out, gets 401 at once. The list shows when and from which address each token was used last.
- **Example:** `curl -X POST -H "Authorization: Bearer bdfu_…" -H "Content-Type: application/json" -d '{}' https://<server>:9555/api/jobs/<job id>/run` starts a job.
- Creating and deleting a token is noted in the server log (name, prefix, user).

## Monitoring with Prometheus

The server serves Prometheus metrics at `https://<server>:9555/metrics`. It only answers the scrape and sends nothing anywhere. `deploy/monitoring/` has:
- the scrape configuration for plain Prometheus and the Prometheus Operator;
- alert rules, as a rule group and as a `PrometheusRule`;
- a Grafana dashboard.

- **Access:** create a token with *Metrics only* under *API tokens* and put it into the scrape configuration (`authorization: credentials_file`). Signed-in users and full tokens may read `/metrics` too. Metric labels name VMs, jobs, pools, storages and repositories.
- **TLS:** Prometheus verifies the server certificate. With the server's own self-signed certificate, give Prometheus that certificate as `ca_file`. Replace it when the server issues a new one, which happens shortly before expiry (5 years) or when the host name changes. A certificate from your CA (`Kestrel:Certificates:Default`) avoids this.
- **Settings** (`"Metrics": { … }`):
  - `Enabled` (default `true`; `false` removes `/metrics`);
  - `CatalogInterval` (default `00:01:00`): how often VM, repository, agent and SQL state are read;
  - `PoolInterval` (default `00:05:00`): how often each pool's storages and snapshots are read, read only with three XAPI calls per pool;
  - `AgentOfflineAfter` (default `00:10:00`).
  
  A scrape never waits for the database or a pool: it reads the last values.

What is measured (prefix `bdfu_`; `pool` is the connection name of a pool or vCenter, `storage` the SR or datastore name, or several joined with `+`). For vCenters the storage and snapshot gauges show the datastores and the VMs' snapshots; transport `hotadd` is a disk read through a backup proxy:

| Metric | Type | What |
|---|---|---|
| `bdfu_snapshot_duration_seconds` {pool, storage, disks, kind} | histogram | The `VM.snapshot` call (`kind` `snapshot`), or the VM's pause in a snapshot with memory (`kind` `checkpoint`). The bucket 10 s is the limit of a VSS freeze |
| `bdfu_snapshot_gate_wait_seconds` {pool, storage} | histogram | Wait for snapshots of other VMs on the same storage |
| `bdfu_snapshot_disk_skew_seconds` {pool, storage} | histogram | Time between the first and the last disk capture (XAPI snapshots disks one after another; from the disks' `snapshot_time`, whole seconds). VMs with two or more disks |
| `bdfu_snapshot_release_seconds` {pool, storage} | histogram | Removing the snapshot after the backup (`VM.destroy`, `VDI.data_destroy`) |
| `bdfu_guest_writes_held_seconds`, `bdfu_guest_freeze_seconds` {method} | histogram | How long the guest held its writes (`vss` or `sql`), and how long the freeze took |
| `bdfu_snapshots_total` {pool, storage, consistency, method} | counter | Snapshots by consistency (`application`, `crash`) and guest processing (`vss`, `sql`, `none`) |
| `bdfu_backup_disk_bytes_total` {pool, storage, transport, image, category} | counter | Disk bytes (`image` `disk`, or `memory` for the RAM image of a snapshot with memory) by transport (`nbd`, `http-export-vhd`, `http-export-raw`) and category (`read`, `unchanged`, `zero`, `deduped`, `new`, `stored`) |
| `bdfu_backup_disk_read_seconds_total` {pool, storage, transport} | counter | Time spent reading disks; read bytes divided by it is the throughput |
| `bdfu_backup_full_reads_total` {pool, reason} | counter | Disks read in full: `first_backup`, `active_full`, `memory_image`, `cbt_reenabled`, `cbt_disabled`, `change_data_gone`, `cbt_error`, `size_changed`, `index_unreadable`, `no_change_data`, `other` |
| `bdfu_transport_fallbacks_total` {pool, storage, from, to, reason} | counter | Disks read with the HTTP export instead of NBD: `no_endpoint`, `insecure_only`, `unreachable` |
| `bdfu_nbd_connect_seconds` {pool, host, result} | histogram | NBD connection attempts: `ok`, `timeout`, `refused`, `tls`, `error` |
| `bdfu_nbd_reconnects_total` {pool, host} | counter | NBD connections that broke while a disk was read and were opened again |
| `bdfu_hotadd_attach_seconds` {pool, storage, proxy} | histogram | vSphere: attaching a snapshot's disk to a backup proxy VM (the reconfiguration of the proxy VM) |
| `bdfu_proxy_connected`, `bdfu_proxy_open_disks` {proxy} | gauge | Backup proxies: 1 while connected, 0 once gone (proxies that connected since the server started); disks the server has open through each |
| `bdfu_proxy_repository_disk_up` {proxy, disk} | gauge | Repository disks of connected proxies: 1 while mounted and answering, 0 when not (alert *BackdafuckupRepositoryDiskDown* after 10 minutes) |
| `bdfu_array_snapshot_seconds` {storage_system} | histogram | Backup from storage snapshots: taking the array snapshot of a batch |
| `bdfu_array_batch_vms` {storage_system} | histogram | VMs served by one array snapshot |
| `bdfu_vm_snapshot_lifetime_seconds` {storage_system, path} | histogram | How long a VM snapshot existed when it was released before its disks were read (path `array`) |
| `bdfu_array_fallback_total` {storage_system, reason} | counter | VMs meant for an array snapshot that were read from their VM snapshot (`no_proxy`, `iscsi_login`, `replication_secondary`, `lvhd_refused`, `vmfs_in_use`, `vmfs_unsupported_<why>` (`rdm`, `encrypted`, `other_vmfs_version`, `vmfs_l`, `cowd`, `chain_leaves_datastore`, `unverified_structure`), `vmfs_not_found`, `vmfs_corrupt`, `lun_error`, `array_error`, `not_found`, `release_failed`, `verify_mismatch`, `verify_unavailable`) |
| `bdfu_array_verify_total` {storage_system, method, result} | counter | Checks of disks read from array snapshots (`passed`, `mismatch`): method `verify` against the VM snapshot (verify mode), `cbt-unchanged` against the previous restore point |
| `bdfu_array_leftovers` {storage_system} | gauge | Snapshots and presentations of this server on a storage system that no running session uses |
| `bdfu_array_reader_tripped` {storage_system, reader} | gauge | 1 while an experimental reader (`lvhd`, `vmfs6`) is switched off for a storage system after a difference |
| `bdfu_instant_recovery_sessions` {state} | gauge | Instant recoveries this server runs, by state |
| `bdfu_instant_recovery_age_seconds`, `bdfu_instant_recovery_overlay_bytes`, `bdfu_instant_recovery_overlay_limit_bytes`, `bdfu_instant_recovery_last_io_timestamp_seconds`, `bdfu_instant_recovery_migration_progress_ratio` {session, vms, host} | gauge | Per instant recovery: how long it runs, what its VMs wrote and its write limit (if set), when the host last read or wrote its datastore, the progress of a migration |
| `bdfu_instant_recovery_overlay_free_bytes` | gauge | Free space for overlays above `InstantRecovery:FreeSpaceReserveBytes` |
| `bdfu_instant_recovery_read_bytes_total` {source}, `bdfu_instant_recovery_write_bytes_total` | counter | What hosts read from instant recovery datastores (`overlay`: written by the VMs, `backup`: restore points, `zero`) and wrote |
| `bdfu_instant_recovery_cache_hits_total`, `bdfu_instant_recovery_cache_loads_total`, `bdfu_instant_recovery_cache_bytes` | counter, gauge | Chunks of restore points from the memory cache vs. loaded from the repositories, and the cache's size (`InstantRecovery:CacheBytes`) |
| `bdfu_instant_recovery_migrations_total` {result} | counter | Migrations to production storage (`succeeded`, `failed`) |
| `bdfu_nfs_requests_total` {proc, status}, `bdfu_nfs_request_seconds` {proc}, `bdfu_nfs_connections` | counter, histogram, gauge | The NFS server for instant recovery: calls by procedure and result, their time, open connections |
| `bdfu_sessions_total`, `bdfu_session_duration_seconds` {kind, result} | counter, histogram | Finished sessions |
| `bdfu_sessions_running`, `bdfu_sessions_queued` {kind} | gauge | Sessions now |
| `bdfu_vm_backups_total` {backup_job, result} | counter | Backups of single VMs, each attempt |
| `bdfu_restore_bytes_total` {pool} | counter | Bytes written by VM restores |
| `bdfu_vm_last_backup_timestamp_seconds`, `bdfu_vm_stale`, `bdfu_vm_no_restore_point`, `bdfu_vm_restore_points` {backup_job, vm} | gauge | Per VM and job, with the same rules as *Backups & Restore* |
| `bdfu_vm_last_backup_result` {backup_job, vm, result} | gauge | 1 for the result of the VM's last attempt (last 14 days) |
| `bdfu_vm_last_snapshot_seconds`, `bdfu_vm_last_disk_skew_seconds`, `bdfu_vm_last_writes_held_seconds` {pool, vm} | gauge | The VM's last snapshot, since the server started |
| `bdfu_storage_size_bytes`, `bdfu_storage_used_bytes`, `bdfu_storage_virtual_allocation_bytes`, `bdfu_storage_min_free_ratio` {pool, storage, type} | gauge | Space of each storage, and the free share below which backups refuse to snapshot (`Xen:MinStorageFreePercent`) |
| `bdfu_storage_vdis` {pool, storage, kind} | gauge | Disks by kind: `disk`, `snapshot`, `cbt_metadata`, `unmanaged` (base copies). On LVM storage each is a logical volume, and more of them make every snapshot slower |
| `bdfu_pool_snapshots`, `bdfu_pool_snapshot_oldest_seconds` {pool, owner} | gauge | VM snapshots in the pool, ours (`backdafuckup`, tagged) or `other` |
| `bdfu_pool_vm_disks` {pool, cbt} | gauge | Regular disks with and without changed block tracking |
| `bdfu_pool_poll_success`, `bdfu_pool_poll_seconds` {pool} | gauge | The last read of the pool. On failure the storage values stay as last read |
| `bdfu_repository_size_bytes`, `bdfu_repository_free_bytes`, `bdfu_repository_stored_bytes`, `bdfu_repository_restore_points` {repository} | gauge | Volume of each repository, and what its VM restore points stored |
| `bdfu_repository_format`, `bdfu_repository_packs`, `bdfu_repository_pack_bytes`, `bdfu_repository_index_entries`, `bdfu_repository_index_memory_bytes` {repository} | gauge | Format (1 = one file per chunk, 2 = pack files) and the packs and index of each repository |
| `bdfu_repository_unused_bytes`, `bdfu_repository_packing_unfinished` {repository} | gauge | Unused bytes left in packs after the last garbage collection; 1 while a converted repository still has chunk files to pack |
| `bdfu_repository_repacked_bytes_total`, `bdfu_repository_packed_loose_chunks_total` {repository} | counter | Bytes copied out of sparse packs by garbage collection; chunk files moved into packs after a conversion |
| `bdfu_repository_extent_state` {repository, scale_out, state}, `bdfu_repository_chains` {repository, scale_out} | gauge | 1 for each extent's state (active, sealed, evacuating, maintenance, offline); the chains whose new data goes there |
| `bdfu_scaleout_size_bytes`, `bdfu_scaleout_free_bytes`, `bdfu_scaleout_max_free_ratio`, `bdfu_scaleout_pending_source_deletes` {scale_out} | gauge | All extents' size; free space on the extents that take new chains, and the largest free share among them; copies of moves still to delete |
| `bdfu_repository_move_bytes_total` {scale_out} | counter | Bytes copied between extents by moves |
| `bdfu_copy_bytes_total` {copy_job, path} | counter | Stored bytes copy jobs sent (the chunks the target lacked); `path` is `server`, `proxy` (copied on the proxy that holds both repositories) or `proxy-to-proxy` |
| `bdfu_data_path_recorders` | gauge | Sessions whose data path is being recorded now |
| `bdfu_data_path_tick_seconds` | histogram | Time one update of all recorded data paths took (read the flows, compute, push, write) |
| `bdfu_data_path_pushes_total` | counter | Data path updates sent to the console |
| `bdfu_copy_pending_restore_points`, `bdfu_copy_lag_seconds` {copy_job} | gauge | Restore points of a copy job's backup jobs not copied yet, and how long the oldest of them exists (0: none waits). Alerts: *BackdafuckupCopyLagging* (more than two days behind), *BackdafuckupCopyJobFailed* |
| `bdfu_agents` {state}, `bdfu_agent_last_contact_timestamp_seconds` {agent} | gauge | Guest agents online and offline |
| `bdfu_sql_last_log_backup_timestamp_seconds`, `bdfu_sql_log_backup_interval_seconds` {vm, sql_instance, database} | gauge | Newest log backup per database and the job's interval. A database that the newest run of its VM no longer saw (dropped) is left out |
| `bdfu_artifacts_pending` | gauge | Snapshots and disks still to be removed or reduced (retried every 10 minutes) |
| `bdfu_k8s_snapshot_ready_seconds` {cluster, driver} | histogram | From creating a VolumeSnapshot of a PVC until it is ready to use |
| `bdfu_k8s_snapshot_lifetime_seconds` {cluster, driver} | histogram | How long a VolumeSnapshot existed, until its content was gone (keep it short: vSphere allows 3 per volume) |
| `bdfu_k8s_mover_start_seconds` {cluster, mode} | histogram | From creating a mover pod until it runs (`backup`, `restore`, `files`): scheduling, image pull, and on vSphere the copy of the snapshot |
| `bdfu_k8s_hooks_total` {cluster, phase, result} | counter | Backup hooks in pods: `pre`/`post`, `ok`/`failed`/`timeout` |
| `bdfu_k8s_agent_connected` {cluster} | gauge | 1 while a cluster's agent is connected, 0 once it is gone (clusters whose agent connected since the server started) |
| `bdfu_tape_agent_connected` {agent} | gauge | 1 while a tape agent is connected, 0 once it is gone (agents that connected since the server started) |
| `bdfu_tape_written_bytes_total` {pool} | counter | Bytes written to tape (blocks with their headers) |
| `bdfu_tape_read_bytes_total` {pool} | counter | Bytes of chunks brought back from tape |
| `bdfu_tape_media` {pool, state} | gauge | Tapes of a pool by state (Appendable, Full, Expired, Damaged, …) |
| `bdfu_tape_media_sets` {pool, state} | gauge | Media sets by state (Open, Closed, Expired) |
| `bdfu_tape_pool_usable_media` {pool} | gauge | Tapes the pool can write to now (its open set's appendable tape, and expired, free, blank or unread tapes in its library) |
| `bdfu_tape_operator_requests_pending` | gauge | Requests to the operator a session waits for (a cartridge into a standalone drive) |

Kubernetes namespaces count in the session metrics (`bdfu_sessions_total` and the others) and per job in `bdfu_vm_*` like VMs; `cluster` in the `bdfu_k8s_*` metrics is the cluster's address, or its connection's name when it is reached through its agent.

The .NET runtime (`dotnet_*`), HTTP (`http_server_*`), Kestrel and Npgsql (`db_client_*`) metrics come along. The session log also names the disk-to-disk gap of every snapshot with two or more disks: "Disks of … captured over 9 s …".

## Data and backups of the server itself

| Path (Linux / Windows) | Content |
|---|---|
| `/var/lib/backdafuckup` / `%ProgramData%\backdafuckup` | Encryption key ring (`keys/`), HTTPS certificate, setup token, installation id, caches of S3 repositories (`object-stores/`) |
| `/var/log/backdafuckup` | Log files (30 days) |
| PostgreSQL | Catalog |
| Repository directories | Backup data (self-describing) |

- **Key ring:** back up the `keys/` folder. Without it, the stored pool passwords must be re-entered.
- **Repositories:** they are self-describing. After a loss of the server or the database, add the repository path (or the bucket's folder) again on a new installation. The existing restore points are imported automatically; an S3 repository's cache is rebuilt from the bucket.
- **Installation id** (`installation-id`): it holds the leases of S3 repositories. A new installation takes an S3 repository over after the old one's lease expired (ten minutes), or at once when told to.

## Session statistics

Every backup session shows live statistics for the session, for each VM and for each disk. They are kept in the history. Each disk also writes a summary line to the session log.

| Metric | Meaning |
|---|---|
| Processed | The part of the disks that was dealt with. It splits into the four categories below, which together add up to Processed. |
| Unchanged | Not processed, because change tracking reports no change since the previous restore point. |
| Empty | All-zero data. It is not stored. |
| Already stored | Data that already was in the repository, from this backup, an earlier one or another VM. |
| New | New data before compression. |
| Read | Bytes received from the source. With NBD incrementals this is only the changed data. With the HTTP export it is the whole allocated disk. |
| Transferred | Bytes written to the repository, after compression. |
| Processing rate | Processed divided by the transfer time. For the session, the session run time is used instead. |
| Dedupe | (Already stored + New) / New |
| Compression | New / Transferred |
| Bottleneck | The busiest stage, with the share of time it was busy. **Source** is reading from the hypervisor, **Processing** is hashing and compression, **Target** is writing to the repository. |

**Throughput:** below the figures, a chart shows the session's rates over its run time: *Read* and *Transferred* for a backup, *Restored* and *Sent to the host* for a restore, *Copied* for a move between extents. While the session runs it grows every 10 s and its header shows the current rate; afterwards it shows the average and the peak. Hovering shows both rates at that moment, and *As a table* lists them. The server samples the session's counters every 10 s while data moves (table `session_samples`, deleted with the session); a quiet stretch without progress, such as the next VM's snapshot, is drawn flat at its average. A long session is shown in wider steps, at most about 150 points. `GET /api/sessions/{id}/throughput` returns the same points. Sessions from before this version have no chart.

### Data path

A session also records the way its data and metadata take: the sources it reads, the proxies, the backup server, the repositories (directories, extents, S3 buckets) and tape drives, and the hops between them. Each hop has its transport (`hotadd`, `nbd`, `nbd-direct`, `http-export`, `array-vmfs`, `agent`, `mover`, `tunnel`, `repository lane`, `data port`, `local`, `s3`, `tape`, …), the bytes it carried and its average throughput:

- **Ø since start:** the bytes divided by the time the hop carried data (a hop used by one VM of six is not averaged over the whole session).
- **Ø last 15 minutes.**
- **Bytes per 15 minutes** since the session started, kept with the session.

There are no per-second values. Read hops are measured by the bytes read from the source, the following hops by the bytes written (stored after compression, sent by a copy, written to tape or to a restore target). Metadata (indexes, manifests, plans and status between a proxy and the server) is shown, not measured. The busy shares of the stages (source, processing, target) are put on their hops and machines; one at 85 % or more is named as the bottleneck.

Backups (also from array snapshots, of computers and Kubernetes), copy jobs, moves between extents, tape jobs and restores of whole VMs record their path; a route that is refused and falls back (for example a data port that cannot be reached) is not shown, only the one taken.

- `GET /api/sessions/{id}/data-path` returns the path: the recorder's numbers of its last update while the session runs, else what was written with the session.
- The sessions list carries a one-line summary (`path` on each session: the main route, Ø of its first hop — what the session takes from its source —, the bottleneck).
- While a session runs, the console gets the path every 30 s (only clients that have the session open); the server writes it to the session at most once a minute and at the end.

**Network interfaces:** each hop between two machines shows the interface it leaves and enters by: on the backup server by a route lookup to the peer; on a proxy from the interfaces its agent reports when it connects (name, addresses with prefix, link speed, default gateway), the one whose subnet holds the peer, else the one with the default route. Peers are the proxies as the server and as each other see them, the server as each proxy reaches it (also for the metadata a proxy exchanges with it), the NBD hosts and an array's iSCSI portals the reading proxy reaches, the iSCSI target under a proxy's repository disk, S3 endpoints and restore targets by name. A machine the server does not manage (an array, a NAS, a hypervisor host) shows its address only, in the subnet of a server or proxy interface that holds it; one in no known subnet (reached through a router) stays unresolved. Hops within one machine (a local directory, HotAdd, an array snapshot hot-added by an ESXi host, a proxy's own drive, an iSCSI target served by the proxy itself) have none, nor do machines whose interfaces are unknown (Fibre Channel, agents from before this version).

A repository on a proxy's repository disk gets a hop of its own to the disk's iSCSI target (named after the target's IQN, at the portals the agent logs in to): what is stored goes on to it, what is read comes from it. A disk read from an array snapshot comes from the array (named after the storage, "snapshot on" the array), at the portals the reading proxy reaches, so the hop shows the proxy's interface in the storage network. From the slower end's link speed the hop's **link use** follows (Ø ÷ speed); a link at 85 % or more is the bottleneck before any stage. The networks view puts the machines into bands by these subnets (a subnet inside a wider one of the same path is that network, e.g. a proxy configured with a /24 inside the server's /15); the server, when no data passes it, into the band where the proxies reach it. A computer backed up by its agent has the cards the agent reported with the backup (addresses with prefix, link speed, the card with a gateway as the default route) and the address the server sees it at; its hop to the server or, sending directly, to the proxy gets the card that reaches it.

**Cost and switch:** the numbers come from counters the runners keep anyway; nothing is added per chunk or per network buffer. One timer updates all running sessions every 30 s. Its cost is exported as `bdfu_data_path_tick_seconds` (histogram), with `bdfu_data_path_recorders` (sessions recorded now) and `bdfu_data_path_pushes_total`. `PUT /api/settings/data-path` with `{"recording": false}` (administrators) switches the numbers off for sessions that start from then on: those show their path without numbers, and nothing is counted, timed or pushed.

## Lab verification

The opt-in lab tests run against a real pool. Use a test VM; they create and delete snapshots and a restored copy of the VM.

```bash
export BDFU_LAB_HOST=xcp-host.example.local       # pool master or member
export BDFU_LAB_USER=root
export BDFU_LAB_PASSWORD='...'
export BDFU_LAB_VM=<uuid of a small, running test VM>
export BDFU_LAB_TARGET_SR=<uuid of an SR for the restored copy>
export BDFU_LAB_WAIT_SECONDS=120                   # time for the VM to change some blocks
export BDFU_LAB_TRANSPORT=Automatic                # or NbdOnly / HttpExportOnly
BDFU_LAB_RUN=1 dotnet test --project tests/Backdafuckup.Lab.Tests --filter-trait "Category=Lab"
```

The lab tests are skipped unless `BDFU_LAB_RUN=1` is set for the run, so that a solution-wide `dotnet test` never touches a real pool.

Instead of exporting the variables, you can put the same `KEY=VALUE` lines into `~/.config/backdafuckup/lab.env` (or the file named by `BDFU_LAB_ENV_FILE`). Then the password is not on the command line or in the shell history; protect the file with `chmod 600`. Environment variables take precedence over the file.

To run a single test, add `--filter-method "*Cbt_bit_order_spike"`; add `--output detailed` to see the test output (progress, results) also for passed tests. With the HTTP export, each test reads the whole allocated disk once or twice, so a small VM keeps the run short. If XAPI still reports a snapshot disk in use after the backup, the tests wait for it like the service and print how long it took.

- **`Cbt_bit_order_spike`:** takes two snapshots and compares the real block differences with the CBT bitmap: it fails if incremental backups would miss a changed block, and prints the bit order the pool uses. Make sure the VM writes some data during the wait, e.g. `dd if=/dev/urandom of=/tmp/x bs=1M count=50; sync` (Linux) or `$b = New-Object byte[] 200MB; (New-Object Random).NextBytes($b); [IO.File]::WriteAllBytes("$env:TEMP\bdfu-cbt.bin", $b)` (Windows PowerShell).
- **`Backup_and_restore_roundtrip`:** backs up the VM with the selected transport into a temporary repository, restores it as `<name>-bdfu-labtest` to the target SR, and compares SHA-256 hashes of the restore point and the restored disks (read back with a raw HTTP export).
- **`Http_export_vhd_matches_raw`:** exports a snapshot of the VM as VHD (parsed by backdafuckup) and as raw, and checks that both give the same data. It works without NBD.

The manual checks of file-level restore (downloads, shares, Windows and Linux VMs) are in the [lab runbook](lab-runbook.md).

## Required XAPI permissions

The connection account needs to create and delete snapshots, enable CBT, use NBD or the HTTP export, create VDIs and import VMs. With RBAC, use **Pool Admin** (simplest) or **Pool Operator**. Enabling the NBD network purpose requires Pool Admin.
