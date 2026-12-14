---
audience: [administrator]
group: reference
order: 10
---
# Requirements and network ports

This chapter lists what the backup server, the sources, the guest agents and the backup proxies need, and which network
connections must be open. It is for administrators who plan an installation. The installation itself is in
[Installation](installation.md).

## The backup server

| Item | Requirement |
|---|---|
| Machine | Linux with systemd, or Windows Server; x64. A VM or a separate machine. Not the control domain (dom0) of an XCP-ng host. |
| .NET | None when the server is built self-contained, as in [Installation](installation.md). Otherwise the ASP\.NET Core 10 runtime. |
| PostgreSQL | Version 15 or later, for the catalog: jobs, restore points, history. Usually on the same machine. |
| Repository storage | A directory on a volume mounted on the server, for example an iSCSI LUN. Repositories can also be on backup proxies or on S3-compatible object storage (see [Repositories](repositories.md)). |
| Name resolution | DNS for the host names of pools, vCenters, hosts, shares and VMs. |

## Sources

### XCP-ng and XenServer

| Item | Requirement |
|---|---|
| Pool | XCP-ng 8.3 or XenServer 8. |
| Account | A pool administrator account for the connection (see [Accounts and permissions](permissions.md#xcp-ng-and-xenserver-pools)). |
| NBD network | Recommended: a pool network with the NBD purpose that the backup server reaches. Without it, backups use the slower HTTP export, which reads the whole allocated disk every time. See [XCP-ng and XenServer pools](xcp-ng-pools.md). |

### VMware vSphere

| Item | Requirement |
|---|---|
| vCenter Server | 7.0 or later. A standalone ESXi host is refused: snapshots, changed block tracking and HotAdd need vCenter. The license must allow the vSphere API (the free ESXi does not). |
| Account | A vCenter single sign-on user with the privileges in [vCenter account](permissions.md#vcenter-account). |
| Backup proxy | At least one Linux VM (x64, any distribution with systemd) in the vCenter. See [Backup proxies](#backup-proxies). |
| VMs | Hardware version 7 or later, for changed block tracking. VMware Tools for guest processing without the agent, for installing the agent through the Tools, and for the guests' addresses. |

### Microsoft Hyper-V

| Item | Requirement |
|---|---|
| Hyper-V hosts | Windows Server 2016 or later, standalone or as nodes of a failover cluster. |
| Host agent | The proxy agent for Windows on every host. The server installs it over SMB with a Windows account that is an administrator on the hosts. See [Microsoft Hyper-V](hyper-v.md#host-agents). |
| VMs | Disks as VHDX files, for resilient change tracking; VHD files are read fully each time, pass-through disks are left out. The integration service **Backup (volume shadow copy)** for application-consistent backups without the agent. |

### Kubernetes clusters

| Item | Requirement |
|---|---|
| Cluster | Either the backup server reaches the API server, or the cluster's pods reach the backup server (an agent in the cluster connects out). Built for RKE2 on vSphere with the vSphere CSI driver; any CSI driver with volume snapshots works the same way. |
| Volume snapshots | The snapshot CRDs and the snapshot controller (RKE2 ships both), the CSI driver's snapshotter, and a VolumeSnapshotClass for the driver with `deletionPolicy: Delete`. Volumes on NFS, hostPath and local PVs are backed up file by file without snapshots; CSI volumes without a snapshot class only with the optional node agent. |
| vSphere CSI | Version 3.5 or later. vSphere allows 3 snapshots per volume by default; backdafuckup keeps a snapshot only while its volume is read. |
| Container registry | For the mover image: reachable by the backup server (push) and by the cluster's nodes (pull). |
| Server address | Set under **Backup Infrastructure → Guest Agents**, **Settings**: the mover pods connect to it, like the guest agents. |

See [Kubernetes clusters](kubernetes.md).

### Physical computers

| Item | Requirement |
|---|---|
| Computer | Windows, with the guest agent (see [Guest agents](#guest-agents)). Dynamic disks and Storage Spaces are left out of backups. |
| Network | The computer reaches the backup server on TCP 9555. For the push installation, the server reaches the computer on TCP 445. |

See [Physical computers](computers.md).

## Guest agents

The guest agent makes backups of Windows VMs application-consistent and backs up physical computers.

| Item | Requirement |
|---|---|
| Windows | Windows Server 2016 or later, or Windows 10 or 11. Older systems such as Windows Server 2012 R2 need .NET Framework 4.8 installed. |
| Network | The VM or computer reaches the backup server over HTTPS on TCP 9555. The agent connects out only; nothing has to be opened in the guest. |
| Guest tools | On XCP-ng, the XCP-ng or Citrix VM Tools report the VM's addresses, which the push installation uses. On vSphere, VMware Tools. |
| Push installation | The server reaches the VM on TCP 445 (SMB) and has a Windows administrator account for it. |

See [Guest agents and application-consistent backups](guest-agents.md).

## Backup proxies

| Kind | Requirement |
|---|---|
| Linux proxy | x64 with systemd; 2 vCPUs and 2–4 GB of memory are enough. It reaches the backup server on TCP 9555. As a VM for vSphere: the advanced setting `disk.EnableUUID = TRUE`, a paravirtual SCSI controller with free places for hot-added disks, and access to the datastores of the VMs it serves. |
| Linux proxy for storage snapshots | Also `open-iscsi` installed and a path to the storage system's iSCSI addresses (TCP 3260). |
| Windows proxy | For backups from storage snapshots only: Windows Server 2019 or later, x64, with its iSCSI sessions to the storage systems connected and a host object on each storage system. It reaches the backup server on TCP 9555. |

See [Backup proxies](proxies.md) and [Backup from storage snapshots](storage-snapshots.md).

## Network ports

The tables list each connection from the side that opens it. "Outbound only" means the other side needs no open port.

### The console and the server itself

| From → to | Port | Used for |
|---|---|---|
| Browser → backup server | TCP 9555 (HTTPS) | The console and the API. |
| Prometheus → backup server | TCP 9555 (HTTPS) | Metrics at `/metrics`, with a metrics token. |
| Backup server → PostgreSQL | TCP 5432 | The catalog, usually on the same machine. |
| Backup server → domain controllers | TCP 636 (LDAPS) or TCP 389 (StartTLS) | Sign-in through Active Directory, if you use it. |
| Backup server and browsers → identity provider | HTTPS | Sign-in through an identity provider, if you use it. |

### Guest agents, backup proxies and tape agents

| From → to | Port | Used for |
|---|---|---|
| Guest agent → backup server | TCP 9555 (HTTPS) | The agent's connection, its self-update, and restoring files into Windows VMs and computers. Outbound only. |
| Backup server → Windows VMs and computers | TCP 445 (SMB) | Push installation of the agent. |
| Backup proxy → backup server | TCP 9555 (HTTPS, WebSockets) | The proxy's control connection, disk data and its repository connection. Outbound only. |
| Backup proxy → backup proxy | TCP 9556 | The data port: backups and copies from one proxy straight into a repository on another. Open only while the receiving proxy holds repositories. |
| Computer (agent) → backup proxy | TCP 9556 | Computer backups straight into a repository on the proxy. Without it, the data goes through the backup server. |
| Tape agent → backup server | TCP 9555 (HTTPS) | The tape agent's connection. Outbound only. |

### XCP-ng and XenServer hosts

| From → to | Port | Used for |
|---|---|---|
| Backup server → hosts | TCP 443 (HTTPS) | The pool's API, the HTTP export, restore uploads. |
| Backup server → hosts on the NBD network | TCP 10809 (TLS) | Reading disks over NBD. |
| Backup proxy → hosts on the NBD network | TCP 10809 (TLS) | A proxy that holds the job's repository reads the disks itself. |

### vCenter and ESXi hosts

| From → to | Port | Used for |
|---|---|---|
| Backup server → vCenter | TCP 443 (HTTPS) | The vSphere API. |
| Backup server → ESXi hosts | TCP 443 (HTTPS) | The UEFI variables of VMs; the agent through VMware Tools. |
| Backup proxy → backup server | TCP 9555 (HTTPS, WebSockets) | The disk data. Outbound only. |

### Hyper-V hosts

| From → to | Port | Used for |
|---|---|---|
| Backup server → Hyper-V hosts | TCP 445 (SMB) | Only for installing the host agent. |
| Host agent → backup server | TCP 9555 (HTTPS, WebSockets) | The host agent's control connection and the disk data. Outbound only. |

### Instant recovery

| From → to | Port | Used for |
|---|---|---|
| ESXi hosts (their VMkernel addresses) and XCP-ng hosts → backup server | TCP and UDP 111, TCP 2049, TCP and UDP 20048 | The NFS datastore or storage repository a recovered VM runs from. Only when the NFS server is turned on (see the [configuration reference](configuration.md#instant-recovery-and-its-nfs-server)). |

The NFS server is part of the backup server. On Linux, the kernel's NFS server must not run; on Windows, the role
*Server for NFS* must not be installed: both hold the same ports.

### Restoring files

| From → to | Port | Used for |
|---|---|---|
| Backup server → file servers, domain controllers, DFS namespace servers | TCP 445 (SMB) | Restoring files onto a network share, and resolving DFS paths. |
| Backup server → Linux VMs | TCP 22 (SSH) | Restoring files into Linux VMs. |

### Kubernetes

| From → to | Port | Used for |
|---|---|---|
| Backup server → Kubernetes API servers | TCP 6443 (HTTPS) | Inventory, objects, snapshots, mover pods, hooks. Not needed for clusters reached through their agent. |
| Mover pods → backup server | TCP 9555 (HTTPS) | Volume data of backups and restores, files of a file restore into a PVC. Outbound only. |
| Cluster agent → backup server | TCP 9555 (HTTPS, WebSockets) | For clusters reached through their agent. Outbound only. |
| Backup server → container registry | HTTPS (the registry's port) | Pushing the mover image. |
| Cluster nodes → container registry | HTTPS (the registry's port) | Pulling the mover image. |

### Storage systems, S3 and iSCSI

| From → to | Port | Used for |
|---|---|---|
| Backup server → storage system | HTTPS (the storage system's API) | Snapshots for backups from storage snapshots. |
| Backup proxy with SAN access → storage system's iSCSI addresses | TCP 3260 | Reading storage snapshots. |
| Backup server or the proxy that holds the repository → S3 endpoint | HTTPS | S3 repositories. |
| Linux backup proxy → iSCSI target | TCP 3260 | Repository disks on a LUN of your storage. |
