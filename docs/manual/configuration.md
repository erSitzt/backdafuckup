---
audience: [administrator]
group: reference
order: 40
---
# Configuration reference

This chapter lists the settings the backup server reads from its configuration file when it starts. It is for
administrators. Most settings have good defaults: a new installation needs only the connection to its catalog database.
Settings that you change in the console (sign-in, the server address for agents, the mover image) are not here; see
[Settings](settings.md).

## Where the configuration lives

| Server | File |
|---|---|
| Linux | `/etc/backdafuckup/appsettings.json` |
| Windows | `%ProgramData%\backdafuckup\appsettings.json` |

The file is JSON. A key written `Engine:MaxConcurrentBackupSessions` in this chapter is a section and a value in it:

```json
{
  "Engine": {
    "MaxConcurrentBackupSessions": 2
  }
}
```

- **Restart the service** after a change; the server reads the file only when it starts:
  `sudo systemctl restart backdafuckup` on Linux, `Restart-Service backdafuckup` on Windows.
- **Durations** are written `hh:mm:ss` (`00:30:00` is 30 minutes) or `d.hh:mm:ss` (`3.00:00:00` is three days).
- **Sizes** ending in `Bytes` are in bytes (`2147483648` is 2 GiB); sizes ending in `MiB` are in MiB.
- **Environment variables** with the prefix `BDFU_` override the file. Write the key with two underscores instead of
  each colon: `BDFU_ConnectionStrings__Catalog`, `BDFU_Engine__MaxConcurrentBackupSessions`. This keeps a password out of
  the file, for example in a systemd drop-in.

A minimal file, as the installation writes it:

```json
{
  "ConnectionStrings": {
    "Catalog": "Host=localhost;Database=backdafuckup;Username=backdafuckup;Password=CHANGE-ME"
  },
  "Server": {
    "HttpsPort": 9555
  },
  "Engine": {
    "MaxConcurrentBackupSessions": 1,
    "MaxConcurrentRestoreSessions": 2,
    "SessionHistoryDays": 180
  },
  "InstantRecovery": {
    "Enabled": false,
    "ListenAddress": "0.0.0.0",
    "PortmapperMode": "Automatic"
  }
}
```

## Catalog database

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStrings:Catalog` | none (required) | The PostgreSQL connection string of the catalog: `Host=…;Port=5432;Database=…;Username=…;Password=…`. |

At its start the server waits up to 3 minutes for the database, for example while PostgreSQL is still starting at boot,
and logs each attempt with host and port. A wrong password or database name stops it at once.

## Web server, port and certificate

| Key | Default | Meaning |
|---|---|---|
| `Server:HttpsPort` | `9555` | The HTTPS port of the console, the API, the agents and the proxies. |
| `Kestrel:Certificates:Default` | not set | Your own certificate on the server's own port (`Server:HttpsPort`), instead of the self-signed one. |
| `Kestrel:Endpoints` | not set | Your own endpoints and certificate. When this section exists, it replaces `Server:HttpsPort` and the server's own certificate. |

Without these the server makes a self-signed certificate for its host name, its fully qualified name,
`localhost` and its addresses, and keeps it in its data directory. It issues it again with the same key shortly before
it expires (after 5 years) and when the host's name changes. Guest agents, proxies and mover pods pin its key, so they
keep trusting it.

To use a certificate of your own certificate authority, name it in `Kestrel:Certificates:Default` (a PFX file, or a PEM
file with `KeyPath`). The server keeps its port:

```json
{
  "Kestrel": {
    "Certificates": {
      "Default": {
        "Path": "/etc/backdafuckup/backup01.example.com.pfx",
        "Password": "…"
      }
    }
  }
}
```

For other addresses or ports, give full endpoints with the certificate instead:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:9555",
        "Certificate": {
          "Path": "/etc/backdafuckup/backup01.example.com.pfx",
          "Password": "…"
        }
      }
    }
  }
}
```

> [!IMPORTANT]
> With your own certificate, guest agents check it against the trusted certificate authorities of their Windows. Mover
> pods in Kubernetes clusters contain no internal certificate authorities: set `Agent:ServerPins` (see
> [Guest agents and pins](#guest-agents-and-pins)) so that they trust the server.

## Directories

| Key | Default on Linux | Default on Windows | Meaning |
|---|---|---|---|
| `Paths:ConfigDirectory` | `/etc/backdafuckup` | `%ProgramData%\backdafuckup` | Where `appsettings.json` is read from. |
| `Paths:DataDirectory` | `/var/lib/backdafuckup` | `%ProgramData%\backdafuckup` | The key ring, the server's certificate, the setup token, the installation id, caches of S3 repositories, overlays of instant recoveries. |
| `Paths:LogDirectory` | `/var/log/backdafuckup` | `%ProgramData%\backdafuckup\logs` | The server log and the audit log as JSON lines. |

`Paths:ConfigDirectory` says where the configuration file is, so set it as an environment variable of the service:
`BDFU_Paths__ConfigDirectory=/srv/backdafuckup/etc` (without the prefix works as well). The data and log directories
can also be set in the configuration file. On Linux, add a changed directory to `ReadWritePaths` of the service as well.

## Sessions and repositories

| Key | Default | Meaning |
|---|---|---|
| `Engine:MaxConcurrentBackupSessions` | `1` | Runs of VM and Kubernetes backup jobs at the same time. More wait in the queue. |
| `Engine:MaxConcurrentComputerBackupSessions` | `2` | Runs of computer jobs at the same time, beside those of VM jobs, so that a run that waits for computers does not hold back the VM jobs. |
| `Engine:MaxConcurrentRestoreSessions` | `2` | Restores of entire VMs and namespaces at the same time. |
| `Engine:MaxConcurrentFileRestoreSessions` | `2` | Restores of files and folders (to a share or into a VM) at the same time. |
| `Engine:MaxConcurrentCopySessions` | `2` | Runs of backup copy jobs at the same time. |
| `Engine:SessionHistoryDays` | `180` | Finished sessions older than this are deleted from **History**. |
| `Engine:CopyMinInterval` | `00:05:00` | A copy job that runs right after its backup jobs starts at most this often, so a burst of runs becomes one copy. |
| `Engine:CopyCatchUpInterval` | `01:00:00` | A copy job with work left (its target was offline, a copy failed) starts again after this long. |
| `Engine:CopyResumeHold` | `3.00:00:00` | Automatic garbage collection of a repository waits this long for interrupted copies into it to be finished. |
| `Engine:PackLooseMaxDuration` | `04:00:00` | Converting a repository to pack files: how long one run packs before it queues the next. |
| `Engine:RepackUnusedPercent` | `20` | Garbage collection repacks a pack file once at least this share of its bytes is no longer used. |
| `Engine:RepackMaxBytesPerRun` | `274877906944` (256 GiB) | Garbage collection copies at most this much out of pack files per run; the rest waits for the next run. |

## XCP-ng and XenServer

| Key | Default | Meaning |
|---|---|---|
| `Xen:OneSnapshotPerStorage` | `true` | VMs on the same storage repository are snapshotted one after another. Reading the disks still runs in parallel. Started together on shared storage, each snapshot would take as long as all of them, and a frozen guest would wait. |
| `Xen:MinStorageFreePercent` | `5` | Every storage of a VM must have this much free space (in percent) before the VM is snapshotted; otherwise the VM fails with the storage's name and free space. `0` turns the check off. |
| `Xen:HttpExportFormat` | `Vhd` | The format of the HTTP export, used when NBD is not available. `Vhd` sends only the allocated blocks. `Raw` sends every byte of the disk; use it only if a host rejects the VHD stream. |
| `Xen:HttpImportFormat` | `Vhd` | The format in which restores upload disks. `Vhd` sends only the blocks with data. `Raw` sends every byte; use it only if a host rejects the VHD upload. |
| `Xen:CbtBitOrder` | not set | How the server decodes the hosts' lists of changed blocks bit by bit (`MostSignificantBitFirst` or `LeastSignificantBitFirst`). Unset, it reads them in whole bytes, which is right for any host. |

> [!WARNING]
> Leave `Xen:CbtBitOrder` unset. It only saves reads with chunks smaller than 512 KiB, and a wrong value makes
> incremental backups miss changes.

## Guest agents and pins

| Key | Default | Meaning |
|---|---|---|
| `Agent:ServerPins` | the key of the server's own certificate | SHA-256 hashes of the server certificate's public key (hex), as a list. Guest agents, proxies, tape agents and mover pods trust the server by these. Set them when the server uses a certificate of your own certificate authority. |
| `Agent:ServerUrl` | not set | The address under which the guests reach the server, used only while none is set in the console (**Backup Infrastructure → Guest Agents**, **Settings**). |
| `Agent:MachineAcceptTimeout` | `00:02:00` | How long a computer's agent may take to accept a backup. One that does not counts as offline and is caught up later. |
| `Agent:SqlSnapshotHoldLimit` | `00:02:00` | With the SQL Server snapshot method: the longest time the agent keeps the databases' writes suspended while it waits for the VM snapshot. |
| `Agent:SqlSnapshotLockWait` | `00:30:00` | How long the SQL Server snapshot waits for a running log or full backup of the instance. |
| `Agent:TransferSilenceLimit` | `00:05:00` | A restore of files into a VM fails when its agent neither downloads nor reports for this long. What was written stays. |

## Files and folders

| Key | Default | Meaning |
|---|---|---|
| `FileRestore:IdleTimeout` | `00:30:00` | A file browser closes after this long without use. |
| `FileRestore:MaxMounts` | `4` | File browsers open at the same time. |
| `FileRestore:CacheBytes` | `536870912` (512 MiB) | Memory the file browsers, downloads and restores share as a cache. |
| `FileRestore:DownloadLinkLifetime` | `00:01:00` | A download link works this long, once, for the user who asked for it. |
| `FileRestore:MaxZipEntries` | `1000000` | Files and folders in one ZIP download. Restore larger selections to a share. |
| `FileRestore:MaxAgentTransferItems` | `1000000` | Files and folders in one restore into a VM. |

## SQL Server restores and publishing

| Key | Default | Meaning |
|---|---|---|
| `SqlRestore:MaxConcurrentPublishes` | `8` | Publishes and .bak exports at the same time. |
| `SqlRestore:MaxConcurrentRestores` | `4` | Database restores at the same time. |
| `SqlRestore:MaxOverlayBytes` | `21474836480` (20 GiB) | How much a published database may write in its VM; the agent lowers it so that 1 GiB stays free on that volume. |
| `SqlRestore:LeftoverWaitLimit` | `00:20:00` | After an agent restart, how long a session waits for the agent to come back to delete the files a restore had written. |
| `SqlRestore:CleanupStartDelay` | `00:05:00` | After a server restart, when the server starts to check restores the restart interrupted. |
| `SqlRestore:CleanupGiveUpAfter` | `1.00:00:00` | How long after the restart it keeps checking them. |

## Active Directory explore

| Key | Default | Meaning |
|---|---|---|
| `AdExplore:IdleTimeout` | `01:00:00` | An opened directory backup that nobody uses for this long is closed, and its copy on the domain controller is deleted. |
| `AdExplore:MaxOpen` | `4` | Directory backups open at the same time. |

## Instant recovery and its NFS server

Instant recovery runs VMs straight from a restore point; the backup server serves their disks to the hosts over NFS 3.
The NFS server is **off** until you turn it on here. Before you do, read the requirements in
[Requirements and network ports](requirements.md#instant-recovery) and [Instant recovery](instant-recovery.md).

```json
{
  "InstantRecovery": {
    "Enabled": true,
    "ListenAddress": "0.0.0.0",
    "PortmapperMode": "Automatic"
  }
}
```

| Key | Default | Meaning |
|---|---|---|
| `InstantRecovery:Enabled` | `false` | Opens the NFS ports. |
| `InstantRecovery:ListenAddress` | `0.0.0.0` | An address of the backup server the hosts reach, or all. Each export accepts only the addresses of the host it was made for. |
| `InstantRecovery:AdvertiseAddress` | not set | The address the hosts mount the datastore from. Empty: the listen address if it is one address, else the server's address that routes to the host. Set it when the hosts reach the server through NAT or a name. |
| `InstantRecovery:PortmapperMode` | `Automatic` | `Own`: the server answers the portmapper on port 111 itself. `System` (Linux): it registers its ports with the machine's rpcbind. `Automatic`: its own, or rpcbind on Linux when port 111 is taken or may not be bound. |
| `InstantRecovery:PortmapperPort` | `111` | The portmapper port. ESXi expects 111. |
| `InstantRecovery:NfsPort` | `2049` | The NFS port. ESXi expects 2049. |
| `InstantRecovery:MountPort` | `20048` | The port of the MOUNT protocol. |
| `InstantRecovery:OverlayDirectory` | `instant-recovery` in the data directory | Everything the recovered VMs write. Put it on a volume with room for it. |
| `InstantRecovery:FreeSpaceReserveBytes` | `10737418240` (10 GiB) | Left free on the overlay's volume; beyond it the VMs' writes fail with "no space". |
| `InstantRecovery:CacheBytes` | `2147483648` (2 GiB) | Disk data of the restore points kept in memory, for all running instant recoveries together. |
| `InstantRecovery:MaxConcurrentSessions` | `4` | Instant recoveries at the same time (one datastore each). |
| `InstantRecovery:MaxVmsPerSession` | `8` | VMs in one instant recovery. |
| `InstantRecovery:AgeWarning` | `1.00:00:00` | A running instant recovery warns once it is older. Migrate or stop it. |
| `InstantRecovery:WatchInterval` | `00:00:10` | How often a running instant recovery looks at its VMs (migrated or removed by hand). |

- **Linux:** binding port 111 needs the capability that the supplied systemd unit grants. The kernel's NFS server
  (`nfs-server`) must not run: it holds port 2049.
- **Windows:** the Windows role *Server for NFS* holds ports 111 and 2049 and must not be installed. The installation
  script adds firewall rules for the ports when you run it with `-InstantRecoveryFirewall` (see
  [Installation](installation.md#install-on-windows)).
- **When a port cannot be bound**, the server still starts. Its log names the port and the program that holds it.

## Tape

| Key | Default | Meaning |
|---|---|---|
| `Tape:MailSlotPoll` | `00:00:30` | How often the mail slots are looked into for cartridges an operator put in. `00:00:00` turns it off. |
| `Tape:LoadTimeout` | `02:30:00` | How long a load may wait for the drive (a new cartridge may be calibrated for up to 2 hours). |
| `Tape:ReadyPoll` | `00:00:02` | How often a loading drive is asked whether it is ready. |
| `Tape:OperatorPoll` | `00:00:10` | How often a session that waits for a cartridge in a standalone drive asks the drive. |
| `Tape:OperatorTimeout` | `12:00:00` | How long such a session waits before it fails. |
| `Tape:CacheDirectory` | `tape/cache` in the data directory | Where a VM restore straight from tape keeps the chunks it reads. |
| `Tape:ReserveMiB` | `128` | Kept free before the end of a tape (at least; 0.25 % of a larger cartridge). |
| `Tape:PipelineMiB` | `32` | How much a drive behind a tape agent or proxy keeps in flight. `0` sends every command on its own. |

## Sign-in and API tokens

| Key | Default | Meaning |
|---|---|---|
| `Auth:LoginsPerMinutePerAddress` | `30` | Sign-in requests per minute from one client address. More get "too many requests". |
| `Auth:ExternalTokenIdleDays` | `30` | API tokens of Active Directory and identity provider users stop working when their user has not signed in to the console for this many days. They work again after a sign-in. |

## Audit log

| Key | Default | Meaning |
|---|---|---|
| `Audit:RetentionDays` | `365` | Audit events older than this are deleted, twice a day. |

## Metrics

| Key | Default | Meaning |
|---|---|---|
| `Metrics:Enabled` | `true` | Serves Prometheus metrics at `/metrics`. `false` removes the endpoint. |
| `Metrics:CatalogInterval` | `00:01:00` | How often the state of VMs, repositories, agents and SQL Server log backups is read for the metrics. |
| `Metrics:PoolInterval` | `00:05:00` | How often each pool's storages and snapshots are read for the metrics. |
| `Metrics:AgentOfflineAfter` | `00:10:00` | A guest agent without contact for longer counts as offline in the metrics. |

See [Monitoring with Prometheus](monitoring.md).
