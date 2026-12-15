---
audience: [administrator, operator]
group: reference
order: 50
---
# Troubleshooting

This chapter lists common problems with their cause and what to do. It is for administrators and operators. Many
fixes change the setup and need the Administrator role.

## Where to look first

1. **Home**, card **Needs attention**: failed and missed backups, repositories that run full, offline agents, proxies
   and extents, unreachable connections and storage systems. Each entry leads to the page where you can act.
2. **The session's log:** open **History** and the session. Every problem has a line with its reason, and it names the
   hosts, addresses and ports involved.
3. **The server log**, for problems outside a session: `sudo journalctl -u backdafuckup` or the files in
   `/var/log/backdafuckup` on Linux, the files in `%ProgramData%\backdafuckup\logs` on Windows. It is kept for 30 days.
4. **Administration → Audit Log**, to see who changed or started something (Administrator role).

## The server and the console

| Symptom | Cause | What to do |
|---|---|---|
| The service does not start; its log says that the catalog database is not reachable yet. | PostgreSQL is not running, or the server cannot reach it. The server waits up to 3 minutes for it. | Start PostgreSQL and check the host and port in the connection string (see [Catalog database](configuration.md#catalog-database)). |
| The service stops at once with a database error. | A wrong password or database name in the connection string. | Correct the connection string and restart the service. |
| Linux: the service does not start, and systemd reports a namespace error. | A path in `ReadWritePaths` of the service unit does not exist. | Create the directory, remove it from the unit, or write a `-` before it (`-/mnt/backup`); then `sudo systemctl daemon-reload` and start the service. |
| The console asks for a setup token. | No user exists yet. | Read the token from the server log or the file `setup-token` in the data directory (see [First sign-in](installation.md#first-sign-in)). |
| The browser warns about the server's certificate. | The server uses its own self-signed certificate. | Check the address and accept it, or give the server a certificate of your certificate authority (see the [configuration reference](configuration.md#web-server-port-and-certificate)). |
| An action is greyed out. | Your role does not allow it. | Hover over it: the tooltip names the role it needs. Ask an administrator. |
| A page or an API call answers "Your role … does not allow …; it needs …". | Your role, or your role on an object group, does not reach this. | Ask an administrator for the role, or for a role on a group that holds every object involved. |

## Sign-in and API tokens

| Symptom | Cause | What to do |
|---|---|---|
| "Invalid user name or password." | A wrong name or password. | Check both. An administrator can **Set a new password** for a local user. |
| "Too many failed attempts. Try again in 15 minutes." | A local user entered a wrong password five times. | Wait 15 minutes, or ask an administrator to **Unlock** the user or **Set a new password**. |
| "Too many failed sign-ins for … Try again in … minutes." | More than ten failed sign-ins for this user name within 15 minutes. | Wait for the time shown. |
| A user is marked **locked** under **Users & Roles**. | An administrator locked them, or they are locked after failed sign-ins. | **Unlock** in the user's menu (**⋮**). |
| Active Directory: "… is not in any backdafuckup group of the directory." | The account is in none of the groups set for the roles. | Add the account to a group, or give its group a role on an object group (see [Sign-in through Active Directory](users-and-roles.md#sign-in-through-active-directory)). |
| Active Directory: the sign-in names each domain controller with an error. | No domain controller answered, or the server does not trust a certificate. | Check the names under **Domain controllers**, the ports 636 or 389, and the certificates with **Test** (see [The domain controllers' certificates](users-and-roles.md#the-domain-controllers-certificates)). |
| Identity provider: the sign-in page says the user has none of the role values. | The provider's token carries no value set for a role. | Assign the user an app role or group at the provider (see [Sign-in through an identity provider](users-and-roles.md#sign-in-through-an-identity-provider)). |
| Entra ID stops the sign-in with AADSTS50105. | *Assignment required* is on, and the user is not assigned to the application. | Assign the user or their group to an app role. |
| Entra ID: the sign-in says the groups claim is missing. | Entra ID leaves out the `groups` claim for users in more than 200 groups. | Use app roles and the role claim `roles`. |
| A directory user cannot create an API token. | Directory users get tokens only when a lookup account re-checks them. | An administrator chooses a **Lookup account** under **Administration → Settings**, tab **Active Directory sign-in**. |
| A script gets 401 Unauthorized. | The token is deleted or expired, its user is locked, or its directory or provider user has not signed in for 30 days. | See [API and API tokens](api.md). |

## XCP-ng and XenServer backups

| Symptom | Cause | What to do |
|---|---|---|
| The session log warns that a disk was read with the HTTP export instead of NBD. | No pool network with the NBD purpose that the backup server reaches. The HTTP export reads the whole allocated disk every time. | Turn on NBD on a pool network and let the server reach it on TCP 10809 (see [XCP-ng and XenServer pools](xcp-ng-pools.md)). |
| A VM fails in a job with the **Disk transport** **NBD only**. | NBD cannot be used for its disks. | Make NBD reachable, or choose **Automatic (NBD, otherwise HTTP export)** in the job. |
| NBD connections time out ("no answer to the TCP connection"). | A firewall drops TCP 10809, or the hosts' answers never come back. | Check the firewalls between the server and the hosts, and the hosts' own. The hosts' interfaces in the NBD network need a route back to the server: a gateway, or a server address in the same subnet. |
| NBD connections fail with "Connection refused". | No network has the NBD purpose, or the hosts' NBD service does not listen. | Run the commands below on a host. |
| A backup reads a VM's whole disks again, with a warning about changed block tracking. | The VM was migrated (also within the pool, for example during a rolling pool update), its host crashed or restarted, its disk moved to other storage, or tracking was turned off and on. The warning names the migrations and restarts it found. | Nothing: the next backups are incremental again. Plan one full read of the migrated VMs after each host update. |
| A VM fails before its snapshot because a storage has too little free space. | A snapshot needs room until it is released. Every storage of the VM must have 5 % free by default. | Free space on that storage. The limit is in the [configuration reference](configuration.md#xcp-ng-and-xenserver). |
| A host rejects the HTTP export or a restore upload. | The host does not accept the VHD format. | Switch that format to raw in the [configuration reference](configuration.md#xcp-ng-and-xenserver). |
| The session log says it waited for the snapshot of another VM on the same storage. | VMs on one storage are snapshotted one after another, so that a frozen guest does not wait. | Nothing; reading the disks still runs in parallel. |

To see on a host which network has the NBD purpose, which address each host has on it, and whether the NBD service
listens:

```bash
xe network-list params=uuid,name-label,purpose
xe pif-list params=host-name-label,network-name-label,IP
systemctl status xapi-nbd
ss -ltnp | grep 10809
```

## Guest processing and agents

| Symptom | Cause | What to do |
|---|---|---|
| The backup is crash-consistent with a warning: the guest could not be frozen. | Windows holds the guest's writes for 10 seconds at most, and the VM snapshot took longer. Each disk adds to the snapshot's time. | Put fewer disks into the snapshot: add `[NOBAK]` to the name of disks without backup value. For SQL Server 2022 and later, choose the **Method** **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs**. To fail the VM instead, choose **Fail the VM** under **If the guest cannot be frozen**. |
| A restore point says its disks were captured one after another. | A VM with several disks was backed up without the guest holding its writes. | Turn on **Guest processing** with the agent for VMs whose data spans disks. |
| An agent is offline under **Backup Infrastructure → Guest Agents**. | Its service does not run, the guest cannot reach the server on TCP 9555, or the server address is wrong. | Check the service `BackdafuckupAgent` in the guest, the way out to TCP 9555, and the **Address under which the guests reach this server** under **Settings** on that page. |
| The push installation cannot connect. | TCP 445 is blocked, or the VM reports no address (no guest tools). | Allow TCP 445 from the server, install the guest tools, or install with **Download setup**. |
| The push installation is refused with a local account. | Windows filters network sign-ins of local administrators. | Use a domain account in the local Administrators group, or the built-in Administrator (see [Accounts and permissions](permissions.md#windows-accounts-for-the-guest-agent)). |
| Endpoint protection blocks or reports the push installation. | Copying a file to an admin share and creating a service remotely looks like an attack. | Allow it in your endpoint protection (see [Guest agents](guest-agents.md)), or use the setup package. |
| The session warns that a SQL Server database could not be suspended. | The database is offline, or the account lacks rights. | Use an account that is `sysadmin` on the instance (see [SQL Server accounts](permissions.md#sql-server-accounts)). |
| A database's log chain is *broken*. | Another tool took a log backup, the database was restored over, or a log backup is gone from the repository. | Let exactly one tool take log backups: turn off log backups of maintenance plans and other products. The next run starts a new chain with a full backup. |
| A computer's task ends with the warning "offline". | The computer was off at the scheduled run. | Nothing: the job catches it up once its agent is online again. |

## VMware vSphere

| Symptom | Cause | What to do |
|---|---|---|
| Adding a host is refused. | It is a standalone ESXi host. | Add its vCenter. |
| A VM fails because no backup proxy can read its disks. | No connected proxy is powered on, has a free SCSI place and sees all datastores of the VM. The session log says why each proxy was not used. | Add a proxy on the VM's host or in its cluster, or give the proxy a free place on its SCSI controller (see [Backup proxies](proxies.md)). |
| A disk is left out with a warning. | Independent disks, raw device mappings and multi-writer disks cannot be snapshotted. | Nothing; back up their data another way. |
| A backup reads the allocated areas again, with a warning that names the reason. | Changed block tracking was reset, for example by a quick rollback or a Storage vMotion. | Nothing: the next backups are incremental again. |
| A warning that VMware Tools could not quiesce the snapshot. | The Tools failed in the guest. The snapshot was taken again without quiescing. | Check VMware Tools in the guest, or install the backdafuckup agent. |
| A restored Linux VM does not find a disk named by `/dev/disk/by-id/…`. | Restored disks get new UUIDs. | Name disks by their file system UUID in `/etc/fstab`. |
| The NICs of a restored copy are disconnected. | The original may still run with the same addresses. | Connect them in vCenter once that is sorted out. |

## Restores

| Symptom | Cause | What to do |
|---|---|---|
| The file browser lists a volume as not readable. | It is BitLocker, LUKS, ReFS, Btrfs, Storage Spaces, a dynamic disk, or a striped or thin LVM volume. | Restore the entire VM, or start an instant recovery, and copy the files from there. |
| The newest files are missing in the file browser. | The restore point is crash-consistent; the file system journal is not replayed. | Use an application-consistent restore point, or another one. |
| A ZIP download is refused as too large. | One ZIP holds at most one million files and folders. | Restore the selection onto a network share. |
| The ZIP has a file `_backdafuckup-skipped.txt`. | Links, special files and files whose content cannot be read correctly are left out. | Read the file: it names each item and why. |
| A restore to a DFS path fails on a Linux server. | Short NetBIOS names such as `\\corp\dfs` do not resolve there. | Use the full DNS name: `\\corp.example\dfs\…`. |
| A restore to a share stops early. | The connection was lost, or 100 errors in a row, for example a full share. | Check the share's space and the account's rights, then restore again. |
| **Back into the VM** fails at once. | The agent in the VM is offline, or older than the version that restores files. | Wait until the agent is online; it updates itself after a server update. |
| Single files fail in a restore into a Windows VM. | They are in use in the VM. | Close the program that holds them, and restore them again. |
| A restore into a Linux VM fails and shows two fingerprints. | The VM's SSH host key changed, for example after a reinstall. | Remove the old key under **Administration → Credentials**, **Known SSH hosts**. |
| A restore into a Linux VM says the files do not fit. | The files are staged in `/var/tmp` of the VM first. | Free space there. |
| A restore to the original location stops before writing. | Another running VM has the same name. | Restore to another location, or shut that VM down or rename it first. |
| A restored domain controller warns about its VM generation id. | The VM has no generation id, or it did not change. | Start it without network and handle it by hand. Create domain controllers from templates with a VM generation id. |
| Opening a directory backup fails on a domain controller. | Its Windows is older than the backup's, or it lacks free space for the copy. | Choose a domain controller with the same or a newer Windows and room for the database plus 10 %, at least 1 GiB more. |
| A SQL Server restore as a new database stops: a file exists. | Existing files are never replaced. | Choose other folders or another name. |
| A restored or published database cannot be opened by its account. | The account has `dbcreator` only. | A `sysadmin` gives it the database; the session log names the command. |
| Overwriting a database is refused. | It does not have exactly the files of the backup any more. | Restore it as a new database instead. |
| A computer restored as a VM stops at the firmware's boot menu; the session log warns about its EFI system partition. | The restore point was taken by an agent from before 2026-12-15, which stored part of FAT volumes, such as the EFI system partition, as zeros. | Back the computer up again and restore the new restore point. To repair the restored VM, start it from Windows installation media, press Shift+F10, and run `mountvol S: /s`, then `bcdboot C:\Windows /s S: /f UEFI` (with the drive letter Windows has there). |

## Instant recovery

| Symptom | Cause | What to do |
|---|---|---|
| Instant recovery is refused because the NFS server is off. | It is off until it is turned on in the configuration. | Turn it on (see the [configuration reference](configuration.md#instant-recovery-and-its-nfs-server)). |
| The session fails: a host "has not reached this server on any of 111/tcp (portmapper), 20048/tcp (MOUNT), 2049/tcp (NFS)". | A firewall between the host and the server, or the host uses another of its addresses. | Let the host's addresses through to the ports in [Instant recovery](requirements.md#instant-recovery). On Windows, the installation script adds the rules (see [Install on Windows](installation.md#install-on-windows)). |
| The server log says that port 111 is in use by rpcbind. | rpcbind holds the portmapper port on Linux. | Leave the portmapper mode on automatic, or register with rpcbind (see the [configuration reference](configuration.md#instant-recovery-and-its-nfs-server)). |
| The server log says that port 2049 is in use. | The kernel's NFS server (Linux) or the role *Server for NFS* (Windows) holds it. | Stop and disable the NFS server, or remove the role. |
| A host cannot be chosen. | It is disconnected, in maintenance mode, or at its limit of NFS datastores. | Choose another host. |
| The start refuses the **Limit for what the VM writes (GiB)**. | The host keeps the VMs' swap files there; the limit must leave room for their memory plus 1 GiB. | Raise the limit to the minimum it names, or leave it empty. |
| ESXi pauses the VM and asks "There is no more space for virtual disk …". | The write limit is reached, or the overlay's volume is full. | **Stop** the instant recovery (what the VM wrote is lost) and start again with a higher limit or none. |
| An instant recovery warns that it runs for more than 24 hours. | It is meant to be migrated or stopped soon. | **Migrate** it to production storage, or **Stop** it. |

See [Instant recovery](instant-recovery.md).

## Disk space

| Symptom | Cause | What to do |
|---|---|---|
| **Needs attention** shows a repository with less than 15 % free or less than 14 days left. | The repository grows faster than its space. | Add space, keep fewer restore points, or add an extent (see [Repositories](repositories.md) and [Scale-out repositories](scale-out.md)). |
| A VM fails before its snapshot, naming a storage's free space. | A storage of the VM has less free space than the limit. | Free space on the storage (see [XCP-ng and XenServer backups](#xcp-ng-and-xenserver-backups)). |
| A domain controller's backup warns that it went on without the directory copy. | Its system volume lacks room for one more copy of the directory database plus 1 GiB. | Free space on the domain controller's system volume. |
| An instant recovery's VMs get "no space" errors. | The overlay's volume on the backup server is full down to its reserve. | Stop or migrate instant recoveries; put the overlay on a larger volume (see the [configuration reference](configuration.md#instant-recovery-and-its-nfs-server)). |
| Overwriting a SQL Server database fails for lack of space. | The restored files need the database's space once more until the previous ones are deleted. | Free that much space on the database's volumes. |

## Kubernetes

| Symptom | Cause | What to do |
|---|---|---|
| `TooManyRequests` … "storage is (re)initializing" | The API server restarts its watch cache. | Nothing at first: the server tries again up to 5 times. If it persists, check the API servers. |
| "403 Forbidden: the ServiceAccount lacks a permission (apply the current setup manifest)" | The cluster has an older manifest, or one without the restore role. | Apply the current setup manifest from the console. |
| "The mover pod … cannot start (ImagePullBackOff)" | The mover image is not in the registry, or the nodes may not pull it. | **Mover image**, **Save and push**; check the pull secret's mode. |
| "The mover for … did not connect to https://…:9555/… within … minutes" | The pod was not scheduled, its volume was not attached, or it cannot reach the server. | Check the address under **Backup Infrastructure → Guest Agents**, **Settings**, and the firewall from the pod network to TCP 9555; look at the pod's events. |
| "The certificate of the backup server … is not trusted" (in the mover's log) | The server uses a certificate of your own certificate authority, which the mover image does not contain. | Set the server's pins (see [Guest agents and pins](configuration.md#guest-agents-and-pins)). |
| "The snapshot … was not ready to use after 10 minutes" | The CSI snapshotter cannot create the snapshot (limit reached, storage, class). | Check the VolumeSnapshot's events and the `csi-snapshotter` log. On vSphere, check the volume's snapshot count. |
| "The namespace … enforces the Pod Security level "restricted"" | A file restore into a PVC of such a namespace. | Download the files as ZIP, or allow "baseline" for the namespace during the restore. |
| "The PVC … is ReadWriteOncePod and used by …" | No second pod may mount the PVC. | Scale the workload to 0 for the restore, or download the files. |
| "PVC …: the StorageClass … does not exist in cluster … (it has …)" | The target cluster lacks the class of a backed-up PVC. | Map the class to one the target has; the preview shows them. |
| "… restored, but owners are not kept: the volume does not let the mover give files to other users" | The target volume is on an NFS export with `root_squash`, or the like. | Allow root on the export for the restore, or fix the owners afterwards; the files are there. |
| "The account may not escalate ClusterRoles in cluster …" | The cluster's setup manifest lacks the right to restore roles. | Apply the current setup manifest with the restore role. |
| "PVC …: objects only, not its data – no VolumeSnapshotClass for the CSI driver …" | The driver has no snapshot class, and no node agent reads the volume. | Add a VolumeSnapshotClass for the driver, or install the node agent; it reads the volume while a running pod has it mounted. |
| "Pod volumes asked for, not backed up: … needs the node agent" | A pod's annotation or the job asks for pod volumes, and the cluster has no node agent (or none on that node). | Install the node agent, or remove the annotation or the job's switch. |
| "The node agent backdafuckup-node/… on node … cannot be reached by exec: … 403" | The setup manifest lacks the node agent's permission. | Apply the current setup manifest. |
| "… does not exist (the pod runs elsewhere, or was replaced)" (node agent) | The pod moved or restarted between the plan and the read. | Run the backup again. |
| The node agent's log says its own pod's folder is missing. | The kubelet's directory of the cluster's platform is not where the kubelet keeps its pods. | Check the cluster's platform on its tab **Platform**; set it by hand with **Set platforms** if it is not recognised. |
| "The kubelet … cannot be reached, or its certificate is neither signed by the cluster CA for … nor its own …" | The kubelet's certificate is from another certificate authority. | Nothing for backups: reads still work, only the kubelet's usage numbers are missing. Take them from Prometheus instead. |
| "Usage numbers of …: …" (warning) | The Prometheus query or the node agent's statistics failed. | **Usage numbers**, **Test** names each query's result; check the address, sign-in, certificate and label filter. |
| "The agent of cluster … is not connected to this server" | The cluster agent's pod does not run, or cannot reach the server. | Run `kubectl -n backdafuckup-system logs deploy/backdafuckup-agent`: it names the server address and the error. |
| "Cannot connect to the backup server … 401" (in the cluster agent's log) | The connect token is not the cluster's current one: the cluster was added again or switched. | Apply the current **Setup manifest with the agent**. |
| "the agent cannot reach the API server …" (server log) | The cluster agent cannot open a connection to the API server inside the cluster. | Check the network policies in `backdafuckup-system`. |

See [Kubernetes clusters](kubernetes.md) and [Restore Kubernetes namespaces](kubernetes-restore.md).

## Report a problem

When you ask for help or report a bug, include:

- the version from **About** (also shown in the top bar);
- the session's log from its page under **History**, with the time of the problem;
- the lines of the server log around that time;
- what you did, and what you expected.

Remove passwords, keys and internal names before you share logs outside your organization.
