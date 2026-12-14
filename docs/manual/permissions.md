---
audience: [administrator]
group: reference
order: 30
---
# Accounts and permissions

The backup server works with accounts of other systems: the hypervisors, the clusters, the guests, storage and
directories. This chapter says which rights each account needs. It is for administrators who prepare these accounts.

Give each account only the rights listed here, and use an account of its own for backdafuckup, so that its actions are
easy to find in the other system's logs.

## Overview

| Account | Used for | Where you enter it | Rights |
|---|---|---|---|
| XCP-ng or XenServer pool account | Backups and restores of the pool's VMs | When you add the pool under **Sources → Virtualization** | [Pool Admin or Pool Operator](#xcp-ng-and-xenserver-pools) |
| vCenter user | Backups and restores of vSphere VMs, instant recovery | When you add the vCenter under **Sources → Virtualization** | [A role with the listed privileges](#vcenter-account) |
| Windows administrator of the Hyper-V hosts | Installing the host agents on Hyper-V hosts and cluster nodes | When you add the host or cluster under **Sources → Virtualization**, and with **Install host agents** there; saved under **Administration → Credentials** | [Administrator on every host](#hyper-v-hosts) |
| Kubernetes ServiceAccount | Backups and restores of namespaces | Created by the setup manifest under **Sources → Kubernetes Clusters** | [The roles of the setup manifest](#kubernetes-clusters) |
| Windows administrator | Push installation of the guest agent | **Administration → Credentials** | [Local administrator in the guest](#windows-accounts-for-the-guest-agent) |
| SQL Server account | SQL Server snapshot, log backups, restores, publishing | **Administration → Credentials** | [sysadmin or dbcreator](#sql-server-accounts) |
| Domain administrator | Opening and restoring Active Directory backups | **Administration → Credentials** | [Domain Admins or Enterprise Admins](#active-directory-accounts) |
| Windows account with write access | Restoring files onto a network share | **Administration → Credentials** | Write access to the target folder |
| Linux account | Restoring files into Linux VMs over SSH | **Administration → Credentials** | `root`, or an account that may use `sudo` |
| Lookup account | Re-checking directory users who sign in through Active Directory | **Administration → Credentials**, then **Administration → Settings** | Reading users and groups in the directory |
| Storage system user | Backups from storage snapshots | **Storage Hardware → Storage Systems** | [The role edit in the volumes' domain](#storage-systems) |
| S3 access key | S3 repositories | **Backup Infrastructure → Repositories** | [Objects in the repository's folder](#s3-repositories) |
| Registry user | Pushing the mover image for Kubernetes | **Sources → Kubernetes Clusters**, **Mover image** | Push to the image's repository; a read-only user for pulling, if you like |

Passwords and keys are stored encrypted with the server's key ring and never shown again.

## XCP-ng and XenServer pools

The connection account creates and deletes snapshots, enables changed block tracking, reads disks over NBD or the HTTP
export, creates disks and imports VMs.

- With role-based access, give it *Pool Admin* (simplest) or *Pool Operator*.
- Turning on the NBD purpose of a pool network needs Pool Admin. You do it once, on a host (see
  [XCP-ng and XenServer pools](xcp-ng-pools.md)).

## vCenter account

Create a role with these privileges and assign it to the backup account on the vCenter, with propagation. Or assign it
on the datacenters, folders, resource pools and datastores the backups use, including the backup proxy VMs.

| Area | Privileges |
|---|---|
| Datastore | Browse datastore · Low level file operations · Allocate space |
| Host → Configuration | Storage partition configuration (instant recovery: mount and unmount its NFS datastore) |
| Network | Assign network (restore) |
| Resource | Assign virtual machine to resource pool (restore) · Migrate powered on virtual machine · Migrate powered off virtual machine (instant recovery: migrate to production storage) |
| Virtual machine → Change Configuration | Add existing disk · Add new disk · Remove disk · Toggle disk change tracking · Modify device settings · Advanced configuration · Rename (restore to the original location) |
| Virtual machine → Edit Inventory | Create new · Remove (restore, and its cleanup when it fails) · Unregister (instant recovery: stop) |
| Virtual machine → Guest operations | Guest operation program execution · Guest operation modifications · Guest operation queries (installing the agent through VMware Tools) |
| Virtual machine → Interaction | Power on · Power off · Guest operating system management (shutdown for restores) |
| Virtual machine → Snapshot management | Create snapshot · Remove snapshot · Revert to snapshot (quick rollback) |

The account is a vCenter single sign-on user, in the vCenter's single sign-on domain. A standalone ESXi host cannot be
added.

Backups of UEFI VMs read the VM's NVRAM file with its UEFI variables, and for an encrypted VM home also its
configuration file, from the VM's ESXi host over HTTPS (TCP 443). Restores write them the same way. The datastore
privileges above cover this.

### VMs with a vTPM

On vSphere a vTPM needs an encrypted VM home. To restore such a VM with its vTPM, the role needs these privileges as
well, on the VM folders and the VMs the restores create:

| Area | Privileges |
|---|---|
| Cryptographic operations | Register VM · Encrypt |
| Virtual machine → Edit Inventory | Register · Unregister |
| Virtual machine → Change Configuration | Add or remove device |

- **Register VM** brings the VM back with its original key, so that the vTPM keeps its contents: the restore
  unregisters the new VM and registers it again with that key. It checks Register VM, Register and Unregister on the VM
  folder first; without one of them, the VM gets a new vTPM as below.
- **Encrypt** gives the VM a new, empty vTPM and encrypts its VM home when the original key cannot be used. Without it,
  the restore warns and creates no vTPM; the VM stays unencrypted.

The session log names a missing privilege by its id, such as `Cryptographer.RegisterVM` or `Cryptographer.Encrypt`.
See [Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

### Managed proxy VMs

For [managed proxy VMs](vsphere.md#managed-proxy-vms), the role needs these privileges as well, on the VM folder,
resource pool, datastore and port group of each cluster the proxy VMs go to. **Test** in the vCenter's managed proxy
settings names any that are missing.

| Area | Privileges |
|---|---|
| Datastore | Allocate space · Browse datastore · Low level file operations |
| Network | Assign network |
| Resource | Assign virtual machine to resource pool |
| Virtual machine → Change Configuration | Add existing disk · Add or remove device · Modify device settings · Extend virtual disk · Advanced configuration · Change CPU count · Change Memory · Set annotation |
| Virtual machine → Edit Inventory | Create new · Create from existing · Remove |
| Virtual machine → Interaction | Power on · Power off · Configure CD media |
| Virtual machine → Provisioning | Clone virtual machine · Deploy template · Mark as template |

## Hyper-V hosts

The Windows account of a [Hyper-V connection](hyper-v.md) is used only to install the host agents: when you add the
host or cluster, and when you select **Install host agents** under **Sources → Virtualization**. It signs in over SMB
(TCP 445), copies the agent to the share `C$` of each host and creates and starts its service there. The connection
does not keep it: you choose it again for each installation.

It must be an administrator on every host of the connection, and on every node of a cluster.

- **A domain account** in the hosts' local Administrators group works directly: `CORP\backup-install` or
  `backup-install@corp.example`.
- **A local account:** as for the guest agent, only the built-in `.\Administrator` works without changes; other local
  accounts need `LocalAccountTokenFilterPolicy=1` (see
  [Windows accounts for the guest agent](#windows-accounts-for-the-guest-agent)). In a workgroup cluster, use an
  account with the same name and password on every node.
- The account signs in with NTLM. If NTLM is blocked by policy on the hosts, install the host agents by hand.

The host agent runs as the local system account of the host. It needs no account of its own: it works through the
host's Hyper-V and failover cluster interfaces, and connects to the backup server with the key it got when it enrolled.
Without the account, install the host agents by hand (see [Host agents](hyper-v.md#host-agents)).

## Kubernetes clusters

The server works in a cluster with a ServiceAccount that the setup manifest creates. Get the manifest under
**Sources → Kubernetes Clusters**, **Setup manifest**, and apply it with `kubectl apply -f backdafuckup-setup.yaml`.
Turn **With the restore role** off for a cluster that is only backed up; turn **With the node agent** on to read pod
volumes and CSI volumes without snapshots.

| Object | What it may do |
|---|---|
| Namespace `backdafuckup-system`, with the Pod Security level `baseline` | The work namespace: temporary PVCs and the mover pods. |
| ServiceAccount `backdafuckup` and its token Secret `backdafuckup-token` | The account the server uses. |
| ClusterRole `backdafuckup-backup` | List and watch every object, Secrets included; `get` only on the kinds it reads by name (core objects, workloads, CRDs, StorageClasses, snapshots), never on everything, which would include the kubelet's API. Create and delete VolumeSnapshots and VolumeSnapshotContents. `get` and `create` on `pods/exec`, for hooks and the node agent. PersistentVolumes, for the read-only copies of volumes read file by file. |
| Role `backdafuckup-work` in `backdafuckup-system` | PVCs, pods and Secrets of the work namespace; changing the image of the cluster agent's Deployment `backdafuckup-agent`. |
| ClusterRole `backdafuckup-restore` (optional, **With the restore role**) | Create, change and delete objects in every namespace, for restores and for the mover pod of a file restore. `bind` and `escalate` on roles and ClusterRoles, to restore RoleBindings and the ClusterRoles of a whole cluster. Together this is as much as cluster-admin. |
| Namespace `backdafuckup-node` with its DaemonSet (optional, **With the node agent**) | The node agent: one pod per node, at the Pod Security level `privileged`, which it needs for its read-only mount of the kubelet's directory. |
| ServiceAccount, ClusterRole and binding `backdafuckup-node` (with the node agent) | `get` on `nodes/stats` only: the kubelets' statistics. |
| Role and RoleBinding `backdafuckup-node-update` (with the node agent) | The server's account may change the image of the DaemonSet `backdafuckup-node`, nothing else there. |

A cluster reached through its agent gets the same roles, plus the agent's Deployment and a Secret with its connect
token. Keep that manifest like a password. On OpenShift, the ServiceAccount also needs a security context constraint
that lets the mover pods run as root (for example `anyuid`); the manifest does not create it.

When the console reports a missing permission, apply the current setup manifest again. See
[Kubernetes clusters](kubernetes.md).

## Windows accounts for the guest agent

The push installation copies the agent over SMB to the VM or computer and creates a service there.

- **A domain account** in the local Administrators group works directly: `CORP\backup-install` or
  `backup-install@corp.example`.
- **A local account:** Windows filters network sign-ins of local administrators (User Account Control). Only the
  built-in `.\Administrator` works without changes; other local accounts need `LocalAccountTokenFilterPolicy=1`, which
  weakens User Account Control.
- If NTLM is blocked by policy, install the agent with the setup package instead (**Backup Infrastructure → Guest
  Agents**, **Download setup**).

On vSphere, with User Account Control on, the installation through VMware Tools also needs the built-in Administrator
or a domain account in the local Administrators group. See [Guest agents](guest-agents.md).

## SQL Server accounts

A Windows account (the agent signs in with it in the guest; `.\name` for a local account) or a SQL Server login. The
agent never stores it.

| Task | Rights on the instance |
|---|---|
| Guest processing with the SQL Server snapshot method | `sysadmin` |
| SQL Server log and full backups | `sysadmin` |
| Publish a database, restore as a new database | `dbcreator` or `sysadmin` |
| Overwrite the original database, export a .bak | `sysadmin` |

With `dbcreator` only, the account attaches a database but cannot open it afterwards; a `sysadmin` can give it the
database. The dialog and the session log say so. See [SQL Server databases](sql-server.md).

## Active Directory accounts

- **Opening and restoring directory backups:** a member of Domain Admins or Enterprise Admins of the domain. The opened
  backup is served only to them, and a restore writes as this account, so the domain's own permissions and auditing
  apply. See [Active Directory](active-directory.md).
- **Lookup account for the sign-in:** a Windows credential that may read users and groups. See
  [Sign-in through Active Directory](users-and-roles.md#sign-in-through-active-directory).

## Storage systems

For backups from storage snapshots on HPE Alletra MP: a user of the storage system's API with the role *edit* in a
domain that holds the volumes. No other rights are needed. The storage system needs the Virtual Copy license. With a
user that may only browse, the console shows the commands for creating host objects, for an array administrator to run.
See [Storage systems](storage-systems.md).

## S3 repositories

The access key needs to list, read, write and delete objects in the repository's folder, and to abort multipart
uploads. The bucket must exist: backdafuckup never creates or deletes a bucket and touches only objects below its
folder. See [S3 repositories](s3-repositories.md).
