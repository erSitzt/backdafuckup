# backdafuckup

<img src="src/Backdafuckup.Web/wwwroot/img/backdafuckup-banner-512x128.png" alt="backdafuckup" width="512" />

**Open-source, self-hosted backup for XCP-ng / XenServer, VMware vSphere, Microsoft Hyper-V, Kubernetes and Windows
computers, with a web console that admins coming from other backup products can use without relearning their workflows.**

backdafuckup makes application-aware backups of Windows servers, SQL Server and domain controllers. It stores them
deduplicated and compressed on a local volume, on backup proxies, in S3 buckets or on tape. From these backups it
restores:

- whole machines, also running instantly from the backup;
- single files;
- SQL Server databases to any second;
- Active Directory objects.

It is licensed under the AGPL-3.0 and uses only documented, public APIs: no vendor SDKs, partner programs or code from
commercial products.

> **Status:** in active development. It is tested in a lab and runs in a reference installation, but it is not yet
> ready for production backups.

![The home screen: the last 24 hours, what needs attention, today's and tonight's runs, the next jobs and the repositories' space](docs/manual/images/home.png)

## A look at the console

| | |
|---|---|
| ![A vSphere backup session with its throughput, data reduction, bottleneck and data path through the backup proxy](docs/manual/images/session-vsphere.png) | ![The Restore menu of a SQL Server VM](docs/manual/images/restore-menu.png) |
| **Every session in detail.** Duration, read and processing rate, deduplication and compression, the bottleneck, a throughput chart, and the data path with the rate of each hop. Here a backup proxy reads a vCenter's disks by HotAdd and writes straight into the repository. | **Restore what you need.** Each restore point offers what it holds: the entire VM, files and folders, SQL Server databases, Active Directory objects. |
| ![A SQL Server database with its restorable time and a slider for the point in time](docs/manual/images/sql-database.png) | ![Backup Jobs of a pool, a vCenter and a Kubernetes cluster, with copy and tape jobs](docs/manual/images/jobs.png) |
| **SQL Server to the second.** Snapshot fulls in the VM backup and log backups every few minutes form one log chain. Pick a second, then restore it as a new database, overwrite the original, publish it without copying, or export a `.bak`. | **One console for every platform.** XCP-ng pools, vCenters, Kubernetes clusters and computers, with copy jobs to a second repository and tape jobs. |
| ![Backups & Restore: VMs and Kubernetes namespaces, grouped by job](docs/manual/images/backups.png) | ![The job editor with the VMs of a pool](docs/manual/images/job-editor.png) |
| **Every VM and namespace with its restore points.** Grouped by job, filtered by content, consistency and age, and VMs that missed a run are marked. Each row says what its restore point holds. | **Jobs in five steps.** Choose the VMs, the repository and retention (with weekly, monthly and yearly copies), application-aware processing, and the schedule. |
| ![Backup Repositories: a directory and an S3 bucket](docs/manual/images/repositories.png) | ![The restore wizard at the step Target](docs/manual/images/restore-wizard.png) |
| **Repositories anywhere.** A directory on the server or on a backup proxy (the data does not pass the server), S3-compatible object storage, or scale-out over several volumes. | **Guided restores.** Restore to the original VM or as a new one, on the host, storage and network you choose. |
| ![Tape: a library with two LTO drives and its slots](docs/manual/images/tape.png) | ![The Inventory of a pool](docs/manual/images/inventory.png) |
| **Tape without vendor tools.** LTO libraries and drives driven directly: encrypted media pools, weekly sets, cartridges loaded and exported from the console. | **The whole inventory.** Every VM with its power state, size, change tracking and newest backup, and the VMs that have no backup. |
| ![Restoring a Kubernetes namespace](docs/manual/images/namespace-restore.png) | ![The objects of a namespace's restore point compared with the cluster](docs/manual/images/namespace-objects.png) |
| **Kubernetes namespaces.** Objects and volume data together; restore a whole namespace, single apps or PVCs, into the same cluster or another one. | **Compare before you restore.** The restore point next to the cluster as it is now: what changed, what was deleted and what is new; restore exactly those objects. |
| ![Users & Roles with roles on object groups](docs/manual/images/users.png) | ![The help for a page, opened next to it](docs/manual/images/help-drawer.png) |
| **Roles for your team.** Read-only, restore operator, operator and administrator, also limited to object groups, plus a SQL publisher role for the database team. Sign in with local accounts, Active Directory or OpenID Connect. | **Help where you need it.** The full manual is in the console. Every page has its own help with tips for your role, and a guided tour introduces the console. |

![The status wall for a screen in the office](docs/manual/images/wall.png)

The pictures show a demo instance with made-up data; `scripts/screenshots.sh` makes them again (see
[Development](#development)). The Kubernetes pictures come from a kind cluster with demo workloads.

## What it does

**Back up**
- **XCP-ng / XenServer:** VM snapshots read over NBD, with incremental backups from changed block tracking. Every restore
  point is complete on its own, so no full backup ever has to be taken again. Snapshots can include the VM's memory.
- **VMware vSphere:** through backup proxy VMs (HotAdd or NBD) with changed block tracking. No VDDK is needed.
- **Microsoft Hyper-V:** standalone hosts and failover clusters with cluster shared volumes, through a host agent the
  server installs on each host. Incremental backups from resilient change tracking (RCT), application-consistent
  through the guest agent or Hyper-V's own backup integration service. Restores onto hosts and into the cluster, quick
  rollback, and instant recovery with the move to production storage.
- **Kubernetes:** namespaces with their objects and the data of their volumes, or a whole cluster.
- **Windows computers:** physical machines, or VMs on platforms it does not back up directly. The agent backs up whole
  disks or chosen folders.
- **From storage snapshots** (HPE Alletra MP): the VM snapshot lasts only seconds, and the data is read from the array.
- **Application-aware:** consistent backups through its own guest agent (VSS); SQL Server snapshot backups with log
  backups every 5 to 60 minutes; domain controllers are recognised.
- **Schedules and retention:** schedules, retries, retention by number of restore points plus weekly, monthly and
  yearly copies.

**Store**
- Its own repository format: deduplicated and compressed, stored in pack files. A repository describes itself, so a new
  server imports it after a disaster.
- **Where:** on a volume of the server, on storage attached to a backup proxy, in S3-compatible object storage, or in a
  scale-out repository over several volumes.
- **Copy jobs** keep a second copy in another repository. **Tape:** LTO libraries and standalone drives, with
  encryption, media pools and operator requests.
- **Encryption and immutability:** any repository can be encrypted (AES-256-GCM, keys from the server's key list). In
  S3 object storage, Object Lock keeps restore points from being deleted or overwritten for a chosen number of days.

**Restore**
- **Entire VMs:** to the original or a new location. **Quick rollback** (vSphere and Hyper-V) writes back only what
  changed since the restore point. **Instant recovery** (XCP-ng, vSphere and Hyper-V) runs a VM straight from the
  backup within minutes, then moves it to production storage while it runs. Restored VMs keep their UEFI variables
  (Secure Boot keys, boot entries), on vSphere and Hyper-V also their vTPM's contents where its key is still there.
- **Files and folders:** as a download, back into the VM through the agent or over SSH, or onto an SMB share.
- **SQL Server databases:** to any second, as a new database, over the original, published without copying, or
  exported as a `.bak` file.
- **Active Directory:** compare the backup with the live directory, then bring back deleted, changed or moved objects
  and group policies.
- **Kubernetes:** namespaces, single apps and volumes, also into another cluster.

**Run it**
- **A web console** that covers jobs, history with full logs, backups and restores, and the infrastructure. Home shows
  what needs attention, and a status wall suits a screen in the office.
- **Roles:** global or per object group. **Sign-in:** local accounts, Active Directory (LDAP) or OpenID Connect. API
  tokens for scripts.
- **Monitoring:** Prometheus metrics, with alert rules and a Grafana dashboard in `deploy/monitoring/`.
- **Help:** the manual in the console, help on every page, and a guided tour.

Planned: Linux computers, and mail and webhook notifications.

## Requirements

- **Backup server:** Linux with systemd, or Windows Server, x64. It needs PostgreSQL 15 or later for its catalog.
- **Sources:** XCP-ng 8.3 or XenServer 8; vCenter 7.0 or later; Hyper-V on Windows Server 2016 or later; Kubernetes;
  Windows 10/11 or Windows Server 2016 or later for the agent.

The details are in [Requirements](docs/manual/requirements.md) and [Installation](docs/manual/installation.md).

**Download:** every [release](https://github.com/erSitzt/backdafuckup/releases) has a signed setup for Windows (it
installs PostgreSQL 17 when the server has none), the server as a ZIP, the tape agent, the tape recovery tool and
`SHA256SUMS.txt`. On Linux, build the server from source as the installation chapter describes. The console shows
administrators when a newer release is out; it never updates itself.

## Development

Requires the .NET 10 SDK. The integration tests and the demo instance need Docker.

```bash
dotnet build backdafuckup.slnx
dotnet test --solution backdafuckup.slnx                                             # unit + integration (needs Docker)
dotnet test --solution backdafuckup.slnx --filter-not-trait "Category=Integration"   # unit only
scripts/test.sh                                                                      # unit + integration, on fewer cores and with less memory
```

The whole suite takes every core and many gigabytes. `scripts/test.sh` runs it at the lowest priority on half of
the cores (at most 6), two test projects at a time, with at most 4 GB of managed heap per process; the script's
header names the variables that change these limits.

**Demo instance.** This command runs the real server and console against simulated systems (an XCP-ng pool, a vCenter,
a Kubernetes cluster, a tape library, volumes), with a made-up company and two weeks of history:

```bash
dotnet run --project tests/Backdafuckup.Demo
```

Then open http://localhost:9600 and sign in as `admin` with the password `demo-password-1`. `scripts/screenshots.sh`
starts the demo and takes the pictures of this README and of the manual into `docs/manual/images/`.

**Development server.** Start the database with `docker compose -f deploy/dev/docker-compose.yml up -d` (PostgreSQL on
localhost:5432). Then run the server; it uses HTTPS on port 9555 and keeps its data in `src/Backdafuckup.Server/.data`:

```bash
export ConnectionStrings__Catalog="Host=localhost;Database=backdafuckup;Username=backdafuckup;Password=backdafuckup-dev"
dotnet run --project src/Backdafuckup.Server
```

The log prints the setup token for the first administrator. Lab tests against a real XCP-ng pool are described in
`docs/internals.md` (Lab verification).

## Documentation

- **User manual:** `docs/manual/`, also in the console under **Help**. How it is written: `docs/manual-style.md`.
  The German version is in `docs/manual/de/`; each user picks the language under **Your Account**.
- **Developer reference:** how it works inside, in `docs/internals.md`.
- **Formats:** how a repository stores backups, byte by byte, with diagrams and a reader in Python:
  [`docs/repository-format.md`](docs/repository-format.md); the tape format: [`docs/tape-format.md`](docs/tape-format.md).
- **Product:** mission, roadmap, tech stack and integration policy in `agent-os/product/`.
- **Specs:** `agent-os/specs/`.

## License

backdafuckup is licensed under the **GNU Affero General Public License v3.0** (see `LICENSE`).
Contributions require signing the Contributor License Agreement, see `CONTRIBUTING.md`.
Third-party components are listed in `THIRD-PARTY-NOTICES.md`.
