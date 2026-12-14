---
audience: [administrator]
group: back-up
order: 12
---
# VMware vSphere

backdafuckup backs up the VMs of a vCenter Server and restores VMs into it. It reads and writes the disks through a
backup proxy: a small Linux VM in the vCenter to which each disk is attached while it is read
([HotAdd](glossary.md#hotadd)). The backup server needs no VMware software.

You need the Administrator role, and:
- vCenter Server 7.0 or later. A standalone ESXi host is not enough: snapshots, change tracking and HotAdd need vCenter.
  The license must allow the vSphere API (the free ESXi does not).
- A vCenter single sign-on (SSO) account with the privileges listed in [Accounts and permissions](permissions.md).
- At least one Linux VM in the vCenter as backup proxy, see [Set up a backup proxy](#set-up-a-backup-proxy). Or let the
  server deploy its own proxy VMs when a run needs one, see [Managed proxy VMs](#managed-proxy-vms).
- VMs with virtual hardware version 7 or later, for change tracking. VMware Tools in the VMs for guest processing
  without the agent, for installing the agent through the Tools, and for the guests' addresses.
- Network paths from the backup server to the vCenter and the ESXi hosts, and from the proxy to the backup server. The
  ports are listed in [Requirements and network ports](requirements.md).

## Add a vCenter

1. Open **Sources → Virtualization** and select **Add pool, vCenter or Hyper-V**.
2. Select **VMware vCenter**.
3. Enter the **Host name or IP address** of the vCenter Server, for example `vcenter01.example.com`. Keep **Port** 443.
4. Select **Next**. backdafuckup connects and shows the vCenter's certificate.
5. Compare the **Certificate SHA-256** with the one your browser shows for the vSphere Client, or with the output of this
   command on the vCenter appliance:

   ```bash
   openssl x509 -in /etc/vmware-vpx/ssl/rui.crt -noout -fingerprint -sha256
   ```

6. If both match, select **Trust certificate**.
7. Check the **Display name**; the address is suggested.
8. Enter the SSO user with its domain, for example `backup@example.local`, and its **Password**.
9. Select **Connect and add**.

backdafuckup takes the certificates of the ESXi hosts from the vCenter. It uses them to copy the agent into guests
through VMware Tools, to read and write the UEFI variables of VMs, and to upload the disk and seed of managed proxy VMs.
Expand the vCenter under **Sources → Virtualization** to see every trusted certificate.

**Rescan** and **Remove** work as for a pool: see [Rescan a pool](xcp-ng-pools.md#rescan-a-pool) and
[Remove a pool](xcp-ng-pools.md#remove-a-pool).

## Change the account

When the password of the vCenter user changes, or the vCenter should use another user:

1. Open **Sources → Virtualization** and expand the vCenter.
2. Select **Change account**, enter the **User** and its **Password**, and select **Sign in and save**.

The server signs in with the new account first and keeps it only when it reaches the same vCenter. Jobs, restore
points and the trusted certificates stay.

## Set up a backup proxy

A job reads the disks of a VM's snapshot through a backup proxy: backdafuckup attaches each disk to the proxy VM, which
serves it to the server through its own connection. Nothing of the disk is copied onto the proxy.

Prepare the proxy VM:
- Linux x64 with systemd, any distribution. 2 vCPUs and 2 to 4 GB RAM are enough.
- The advanced setting `disk.EnableUUID = TRUE`, so that the guest sees the disks' serial numbers.
- A paravirtual SCSI controller with free places for the attached disks, ideally a second one (bus 1) beside the
  controller of the system disk.
- It sees the datastores of the VMs it serves: one proxy on each host with local datastores, one per cluster for shared
  datastores.
- It reaches the backup server on TCP 9555. The proxy opens the connection; the server needs no way into the proxy.

Then install it:

1. Open **Backup Infrastructure → Backup Proxies** and select **Add proxy**.
2. Enter a **Name**, for example the proxy VM's name. It shows in the job logs.
3. Select **Create install token**.
4. Keep **Linux** selected and copy the command.
5. Run the command as `root` on the proxy VM.
6. Wait until the proxy shows as online, then select **Done**.

The command holds a one-time install token and is shown only once. Updates, Windows proxies and repositories on proxies
are described in [Backup proxies](proxies.md).

## How a job chooses its proxy

By default a job chooses automatically. It uses a connected proxy whose VM is powered on, has a free SCSI place and sees
all datastores of the VM, in this order:
1. the proxy that holds the job's repository: it then writes the backup itself, and the data does not pass the backup
   server;
2. a proxy on the VM's host;
3. a proxy in the VM's cluster;
4. the proxy with the fewest disks attached.

The session log names the proxy and why others were not used.

To pin a job to certain proxies, choose them in **Backup proxies** in the job's section **Transport and performance**.
Only those proxies then read its disks, in the same order of preference. If none of them can, the VM fails with the
reason. A proxy marked **only when named** under **Backup Infrastructure → Backup Proxies** serves only the jobs that list
it.

## Managed proxy VMs

Instead of installing proxy VMs yourself, you can let the backup server deploy them. When a backup, a restore or a quick
rollback finds no proxy that can hot-add the VM's disks, the server deploys a proxy VM in the VM's cluster, waits until
its agent connects (about two minutes), and uses it like any other proxy. A storage-snapshot job with only a SAN proxy
gets one for a disk's first backup and for verify mode as well.

Set them up per vCenter:

1. Open **Sources → Virtualization** and expand the vCenter.
2. Under **Managed proxy VMs**, select **Set up managed proxy VMs**.
3. Choose the **Lifecycle**:
   - **Keep running**: one proxy VM per cluster stays, ready for the next run.
   - **Per run**: the proxy VM is removed when no run has used it for the **Grace time**.
4. Check the size: **vCPUs**, **Memory (MB)** and **Disk (GB)**. The defaults (2 vCPUs, 2048 MB, 8 GB) serve a few
   disks at a time.
5. For each cluster whose VMs it serves, select **Add cluster** and choose the **Cluster**, a **Datastore** all its hosts
   see, the **Port group**, and optionally the **VM folder** and **Resource pool**. Keep **DHCP**, or turn it off and enter
   one address with prefix per proxy VM, the **Gateway** and the **DNS servers**. The proxy VM must reach the backup
   server on TCP 9555.
6. Optionally enter **NTP servers**, and **SSH public keys** for the user `bdfu` if you want to log in.
7. Select **Test**. It checks that the objects exist and that the vCenter account has the privileges listed in
   [Accounts and permissions](permissions.md#managed-proxy-vms), and names what is missing.
8. Select **Save**.

What the server does:
- It runs the official Debian cloud image, one dated build per backdafuckup release, and checks its SHA-512 before
  use. The first proxy VM downloads it from `cloud.debian.org` (about 230 MB), or select **Download now**. Without internet
  access, download the file the panel names elsewhere and copy it into the folder the panel shows on the backup server.
  backdafuckup is not affiliated with or endorsed by the Debian project.
- Once per image build and datastore, it makes a template `bdfu-proxy-template-<build>-<datastore>`. A proxy VM is a thin
  clone of it, named with the **Name prefix**, with a small CD that carries its network settings and a one-time install
  token. After the agent has connected, the CD is taken out and its file deleted. Linux locks the CD drive while a CD is
  in, so vCenter asks whether to disconnect it anyway; the server answers Yes. If the CD still stays in, the run warns and
  uses the proxy VM all the same (the token is used up), and the CD's file goes with the VM.
- Nobody can log in with a password. Without an SSH key, SSH is switched off. The VM installs security updates itself,
  and its agent updates with the server like any other proxy.
- Proxy VMs show under **Backup Infrastructure → Backup Proxies** as **managed**. A run uses one only when none of the
  proxies it may choose can read the disks.
- The cleanup removes a proxy VM when managed proxy VMs are turned off, when its cluster is no longer listed, or, per run,
  after the grace time. It touches only VMs and templates the server marked as its own. A deployment that did not finish
  (the server stopped during it) is removed after 30 minutes. When the server starts and once an hour after that, it also
  removes templates no new proxy VM would be cloned from: those of an older image build, those on a datastore no listed
  cluster uses any more, all of them while managed proxy VMs are turned off, and one whose making stopped half-way (the
  server stopped during the upload), together with its folder and the disk uploaded into it.

To remove a proxy VM yourself, select **Remove** beside it, or remove it under **Backup Infrastructure → Backup Proxies**.
A vCenter with managed proxy VMs cannot be removed until they are gone: turn them off and wait for the cleanup, or remove
them first.

## What a vSphere backup does

- The job takes a VM snapshot without memory, named `backdafuckup temporary snapshot`, and deletes it after the disks are
  read. Snapshots you made yourself are never touched. Snapshots with memory are not offered for vSphere VMs.
- The first backup of a VM turns on changed block tracking ([CBT](glossary.md#cbt)), also while the VM runs. The first
  backup reads only the allocated areas of each disk, later ones only the blocks changed since the previous backup. When
  the tracking is reset (for example by a Storage vMotion on some vSphere versions), the next backup reads the allocated
  areas again, with a warning that names the reason.
- Independent disks, raw device mappings and multi-writer disks are left out, with a warning: vSphere does not snapshot
  them.
- Disks a job leaves out of a VM (see [Settings per VM](backup-jobs.md#settings-per-vm)) stay in the VM's snapshot, because
  vSphere snapshots all disks of a VM, but they are neither attached to the proxy nor read.
- With the backdafuckup agent in a Windows VM, guest processing works as for XCP-ng: VSS, SQL Server and Active Directory
  (see [Guest agents](guest-agents.md)). Without the agent, VMware Tools quiesce the snapshot: VSS in Windows
  (application-consistent), frozen file systems in Linux (only file-system-consistent, with a warning). If the Tools
  cannot quiesce, the snapshot is taken again without quiescing, with a warning.
- A job installs a missing agent with its Windows credentials over SMB. When the VM has no address the server reaches on
  port 445, the job installs the agent through VMware Tools: the files go through the VM's ESXi host. With User Account
  Control on, use the built-in Administrator account or a domain account in the local Administrators group.
- For a UEFI VM, the job saves its NVRAM file with the [UEFI variables](glossary.md#uefi-variables), read from the VM's
  ESXi host over HTTPS. The NVRAM file of an encrypted VM home, which a vTPM needs, is saved as the host stores it,
  with the VM's wrapped key. If the file cannot be read, the run warns; the disks are backed up all the same.
- After a crash of the backup server, the cleanup removes leftover backup snapshots and disks still attached to a proxy.

The settings of a job are described in [Backup jobs](backup-jobs.md).

VMs on VMFS6 datastores of an HPE Alletra MP can also be read from array snapshots: see
[Backup from storage snapshots](storage-snapshots.md).

## Restores into the vCenter

Restores write the disks through a backup proxy too, or through a managed proxy VM. How to restore: [Restore an entire VM](restore-vm.md),
[Instant recovery](instant-recovery.md) and [Files and folders](file-restore.md).

A restore writes the UEFI variables back before the VM's first start. A VM with a vTPM comes back with its original key
where the key provider still has it, otherwise with a new, empty vTPM; see
[Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).
