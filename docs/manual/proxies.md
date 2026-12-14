---
audience: [administrator]
group: administration
order: 20
---
# Backup proxies

A [backup proxy](glossary.md#backup-proxy) is a machine with the backdafuckup proxy agent. It reads and writes disks for
the backup server, close to the data. The agent connects out to the backup server; no port has to be opened on the proxy
for that.

This chapter is for administrators. You need the Administrator role to add, change and remove proxies. Everyone with a
global role sees them under **Backup Infrastructure → Backup Proxies**.

## What a proxy does

| Task | Proxy | Read more |
|---|---|---|
| Back up and restore vSphere VMs | A Linux VM in the vCenter. The server attaches each disk of a VM's snapshot to it ([HotAdd](glossary.md#hotadd)). vSphere backups need at least one, which you install, or which the server deploys itself as a [managed proxy VM](vsphere.md#managed-proxy-vms). | [VMware vSphere](vsphere.md) |
| Back up and restore Hyper-V VMs | The Windows proxy agent on each Hyper-V host or cluster node, as its [host agent](glossary.md#host-agent). The server installs it when you add the host or cluster. | [Microsoft Hyper-V](hyper-v.md) |
| Read array snapshots for backups from storage snapshots | A Linux or Windows machine with iSCSI access to the storage array | [SAN access for storage snapshots](#san-access-for-storage-snapshots) |
| Hold repositories | A Linux or Windows machine with a volume for backups | [Repositories on a proxy](#repositories-on-a-proxy) |
| Serve tape drives attached to it | A Linux or Windows machine with the library attached | [Tape drives on a proxy](#tape-drives-on-a-proxy) |

![A vSphere backup session: the backup proxy reads the disks from the datastore by HotAdd and sends the data straight into the repository; only metadata goes to the backup server](images/session-vsphere.png)

One proxy can do several of these. The **Can** column of the list shows what each proxy can do: **HotAdd**, **SAN**,
**Repositories**, **Repository disks**, **Tape-capable**, **Hyper-V** and others. A host agent shows "Hyper-V host
agent" after its host name.

## Requirements

Every proxy:
- reaches the backup server on TCP port 9555 (HTTPS), outbound;
- is x64.

A Linux proxy:
- runs any distribution with systemd; the agent runs as root as the service `backdafuckup-proxy`;
- for vSphere: is a VM in the vCenter with 2 vCPUs and 2 to 4 GB of memory, with the advanced setting
  `disk.EnableUUID = TRUE`, and with a paravirtual SCSI controller that has free places for hot-added disks, ideally a
  second controller (bus 1) besides the system disk's;
- for vSphere: sees the datastores of the VMs it serves. Put a proxy on each host with local datastores, and one per
  cluster for shared datastores.

A Windows proxy:
- runs Windows Server 2019 or later, with `curl.exe` (part of Windows since then);
- is meant for backups from storage snapshots: a physical server that already reaches the arrays over iSCSI (with MPIO),
  for example a backup proxy of another product. It does no HotAdd and writes no restored disks.

The host agent on a Hyper-V host is the same Windows agent, installed by the server; it also writes restored disks. See
[Host agents on Hyper-V hosts](#host-agents-on-hyper-v-hosts).

## Add a Linux proxy

1. Open **Backup Infrastructure → Backup Proxies** and select **Add proxy**.
2. **Name:** shown in job logs, for example the proxy VM's name.
3. Select **Create install token**.
4. Keep **Linux** selected.
5. Copy the command with the copy button and run it as root on the proxy machine.
6. Select **Done**.

The command downloads the agent, checks it, installs it with its systemd unit, enrolls it with the install token and
starts it. The proxy shows as **Online** within seconds.

- The install token is valid for 24 hours and shown only once. The console shows until when it is valid. If it is lost,
  get a new one with the key button of the proxy (see [Renew the install token](#renew-the-install-token)).
- Instead of the command, **download the same script** and run it on the proxy with
  `sudo bash install-backdafuckup-proxy.sh`. **Install by hand instead** shows the single steps.
- Running the command again, with a new token, replaces an installation.

## Add a Windows proxy

1. Open **Backup Infrastructure → Backup Proxies** and select **Add proxy**.
2. **Name:** shown in job logs.
3. Select **Create install token**.
4. Select **Windows**.
5. Copy the line and run it in a PowerShell started as administrator on that server.
6. Select **Done**.

The script downloads `backdafuckup-proxy.exe`, checks it, installs the program in `%ProgramFiles%\backdafuckup Proxy`,
enrolls it and starts the service `backdafuckup-proxy`. Instead of the line, **download the same script** and run it with
`powershell -ExecutionPolicy Bypass -File install-backdafuckup-proxy.ps1`.

What the agent changes on the server:
- iSCSI and MPIO: nothing. It uses the existing sessions and never logs in or out.
- SAN policy: if the policy would bring new SAN disks online, the agent sets it to OfflineShared, as backup proxies
  need, and writes this into its log.
- Disks: it sets each snapshot disk offline and read-only before it reads it. Nothing is ever opened for writing.

Its log is `%ProgramData%\backdafuckup-proxy\proxy.log`. To uninstall it, run `backdafuckup-proxy.exe uninstall` as
administrator; it removes the service, the key, the log and the program.

## Host agents on Hyper-V hosts

Every Hyper-V host, and every node of a failover cluster, runs the Windows proxy agent as its
[host agent](glossary.md#host-agent). It takes the checkpoints of the host's VMs and reads and writes their disks for
backups, restores and instant recoveries. You do not add it with **Add proxy**: the server installs it when you add the
host or cluster under **Sources → Virtualization**, and with **Install host agents** there (see
[Host agents](hyper-v.md#host-agents)).

What the server does for each host:
- It signs in over SMB (TCP 445) with the Windows administrator you chose (see
  [Accounts and permissions](permissions.md#hyper-v-hosts)).
- It adds the host's proxy, named after the host: the first part of its name in lower case, for example `hv01` for
  `hv01.example.com`. An offline proxy of that name is used again, with a new install token.
- It copies the agent to `C:\Program Files\backdafuckup Proxy` and its install token to
  `C:\ProgramData\backdafuckup-proxy`.
- It creates and starts the service `backdafuckup-proxy`, which runs as the local system account and starts with
  Windows.
- It waits up to three minutes until the agent is connected and reports Hyper-V.

A host whose agent is connected is left as it is. The installation needs the server address for agents (see
[Set the server address](guest-agents.md#set-the-server-address)) and stops with a message without it.

In the list, a host agent shows "Hyper-V host agent" after its host name, and **Hyper-V** under **Can**.

What a host agent changes on the host:
- SAN policy, iSCSI and MPIO settings: nothing, when the server installed it.
- If the Hyper-V or failover cluster module for Windows PowerShell is missing, it adds that Windows feature once (no
  restart needed) and writes this into its log.
- For an instant recovery, it starts the Microsoft iSCSI Initiator Service when it is stopped, and presents the restore
  point's disks to its own host until the instant recovery ends (see
  [Hyper-V hosts](instant-recovery.md#hyper-v-hosts)).

It updates itself as every proxy does (see [Updates](#updates)).

To install it by hand instead, add a Windows proxy on the host as described in
[Add a Windows proxy](#add-a-windows-proxy); the agent reports Hyper-V by itself. Installed this way, it treats the SAN
policy as described there. The install script needs `curl.exe`, which Windows Server 2016 does not have: on such hosts,
let the server install the agent.

## SAN access for storage snapshots

For [backups from storage snapshots](storage-snapshots.md), the proxy reads the array's snapshot LUNs over iSCSI.

On Linux, install open-iscsi; the agent makes all other settings itself. It sets the iSCSI initiator name, keeps
LVM from activating volume groups on snapshot LUNs, and stops multipathd and udisks2, and it writes what it changed into
its log (`journalctl -u backdafuckup-proxy`).

```bash
sudo apt install open-iscsi                 # Debian, Ubuntu
sudo dnf install iscsi-initiator-utils      # RHEL and similar
```

Until everything is in place, the proxy shows **SAN:** with the number of missing settings, and its row lists each one
with what to do. A machine that uses multipath devices itself gets no SAN access.

On Windows, connect the iSCSI sessions to the arrays as for their other LUNs.

On every proxy with SAN access, the iSCSI initiator name shows under the proxy's row. Copy it into the proxy's host
object on each array (see [Give the proxies access](storage-systems.md#give-the-proxies-access)), and let the proxy reach
the array's iSCSI addresses (TCP 3260).

## Repository disks

A proxy can make a LUN of your storage into a disk for repositories, so that nobody has to log in to the proxy: a
[repository disk](glossary.md#repository-disk). It works on Linux and Windows proxies that show **Repository disks** in
their **Can** column. On a Linux proxy, install open-iscsi first.

### Prepare a repository disk

1. On your storage, create an iSCSI target with a blank LUN, and let only this proxy's initiator in. The initiator name
   shows under the proxy's row.
2. On **Backup Proxies**, select the proxy's **Repository disks** button.
3. Preparing disks is off by default. Select **Allow**, read the message and select **Allow** again.
4. Enter the **Target (IQN)** and the **Portal(s)** (an address, or address:port; several separated by commas).
5. Select **List the target's LUNs**. The proxy logs in and lists the LUNs. Only a blank LUN can be chosen: no file
   system or partition table, not in use, nothing in its first and last MiB. The others say why not.
6. Choose the LUN.
7. **Name:** up to 12 characters, a to z, 0 to 9 and hyphens.
8. Select **Show what it will do**. The console lists every command and file; nothing is changed yet.
9. Type the last 6 characters of the LUN's serial number and select **Prepare the disk**.

The agent checks once more that the LUN is blank, prepares it and restarts (the proxy is away for about a minute).
- On Linux, it logs in to the target at every boot, makes one partition with an XFS file system and mounts it under
  `/srv/backdafuckup/<name>`.
- On Windows, it keeps the session to the target over reboots, brings the disk online, makes one partition with ReFS
  (NTFS on client editions and before Windows Server 2019) and gives it the highest free drive letter.

Then add a repository on it: **Backup Infrastructure → Repositories**, **Add repository**, **On** the proxy, and select
the disk's chip (see [Add a repository on a backup proxy](repositories.md#add-a-repository-on-a-backup-proxy)).

If a preparation stops halfway, the LUN is no longer blank and is refused from then on. Wipe it on the storage (or with
`sudo wipefs -a` on the proxy) before you try again.

### When the storage is unreachable

The proxy's row shows its repository disks in the **Can** column; the **Repository disks** panel shows each disk's
mount point, size, free space and state.

- While the LUN does not answer, reads and writes wait for up to 10 minutes: a NAS reboot or update only pauses a
  backup.
- After longer, the backup fails with an I/O error and the file system is shut down. The disk then shows the problem,
  and its repositories are offline with the reason. The alert *BackdafuckupRepositoryDiskDown* fires after 10 minutes
  (see [Monitoring with Prometheus](monitoring.md)).
- Once the LUN answers again, a Linux proxy mounts the disk again by itself.

### Remove a repository disk

1. Remove the repositories on the disk first (see
   [Remove a repository from the console](repositories.md#remove-a-repository-from-the-console)).
2. In the proxy's **Repository disks** panel, select **Remove…** next to the disk.
3. Select **Show what it will do** and read the steps.
4. Type the disk's name and select **Remove the disk**.

The disk is unmounted (on Windows: set offline) and no longer connected at boot. Nothing is written to the LUN: its data
stays there, and the LUN counts as not blank if you prepare it again. **Do not allow preparing disks** turns the
permission off again.

## Repositories on a proxy

A proxy that holds a repository writes the backups itself whenever it can read the disks: vSphere disks hot-added to it,
disks on an array snapshot presented to it, and XCP-ng disks it reads over NBD. Their data does not pass the backup
server; the session log says so. Otherwise the server reads the disks and sends only the data the repository lacks.
The host agent on a Hyper-V host reads the disks of its VMs itself: it writes them into a repository it holds, or sends
them to the proxy that holds it.

Network ports for this:
- XCP-ng disks over NBD: the proxy needs a route to the pool's NBD network, TCP 10809. If it reaches no host there,
  another proxy or the server reads the disk.
- From proxy to proxy: when one proxy reads a disk and another proxy holds the repository, the reading proxy writes
  straight into the other proxy's data port, TCP 9556. The port is open only while the proxy holds repositories. On
  Windows the agent adds a firewall rule for it; on Linux it opens the port in ufw or firewalld if one of them is
  active. If the port cannot be reached, the data goes through the server.
- From computers: the agent on a computer whose job writes into a repository on the proxy sends its data to the same
  port, TCP 9556 (see [Physical computers](computers.md#repository-on-a-backup-proxy)). If the computer cannot reach
  it, the data goes through the server.
- From Hyper-V host agents: a host agent that reads a VM sends its disks to the data port of the proxy that holds the
  repository, TCP 9556. That can be another node of the same cluster. If the port cannot be reached, the data goes
  through the server.

The proxy's agent updates itself only while none of its repositories is in use. Add repositories on a proxy as described
in [Add a repository on a backup proxy](repositories.md#add-a-repository-on-a-backup-proxy).

## Which proxy a job uses

A vSphere job uses a connected proxy whose VM is powered on, has a free SCSI place and sees all datastores of the VM. It
prefers the proxy that holds the job's repository, then one on the VM's host, then one in its cluster, then the one with
the fewest disks attached. The session log names the proxy and why others were not used.

A Hyper-V job reads each VM through the host agent of the host that runs it; there is nothing to choose.

An XCP-ng job reads through a proxy only when its repository is on one: that proxy reads the disks over NBD if it
reaches the pool's NBD network (see [Repositories on a proxy](#repositories-on-a-proxy)); otherwise the server reads
them.

To choose for a vSphere job, set **Backup proxies** in the job's **Transport and performance** section. With none chosen
(**Automatic**), the job chooses as above; with a list, only those proxies read its disks.

To keep a proxy for certain jobs only, select its **Only when named** button and confirm with **Only when named**. Jobs
and restores that choose automatically then leave it out; it reads disks only for jobs that name it in their list.
Repositories and tape drives it holds are served as before. The proxy shows "only when named". Select the button again
to let automatic selection use it.

## Tape drives on a proxy

A library attached to a proxy's machine is served by the proxy agent; no tape agent is needed there.

1. Select the proxy's **Tape on** button, read the message and select **Tape on**.
2. Open **Storage Hardware → Tape**, select **Add library** and scan the proxy as the host.

Tape is off by default; until it is on, the agent touches no tape device. A drive or changer that backdafuckup uses
cannot be used by other software at the same time. On a Linux proxy with tape on, the **iSCSI tape library** button
connects the targets of a virtual tape library or an iSCSI bridge. See [Tape](tape.md).

## Updates

After an update of the backup server, each proxy updates itself when it connects and has no disk open. The **Version**
column shows the agent's version. A host agent on a Hyper-V host updates the same way, but not while an instant
recovery runs from it; it updates once the VM is migrated or the instant recovery stopped.

On Linux, a changed systemd unit is not installed this way. When the release notes name one, copy it to the proxy, then
run:

```bash
sudo systemctl daemon-reload && sudo systemctl restart backdafuckup-proxy
```

## Restart the agent

Select the proxy's restart button (its tooltip is "Restart agent") and confirm with **Restart**. The agent ends, and its
service (systemd, or the Windows service) starts it again; it connects again within seconds. The button is shown for
connected proxies. You need the Administrator role.

The agent refuses while sessions have disks open on the proxy, a repository on it is in use, one of its tape drives is
busy or, on a Hyper-V host, an instant recovery runs from it; the message says which. Restart it when that has ended.

A restart is rarely needed. The server asks each connected proxy for its addresses and network interfaces every minute,
so a network card added or changed on the proxy shows in the **Addresses** column, and counts for proxy and address
choice and the data path view, within a minute.

## Renew the install token

Use a new install token when you install the agent again (a new machine, a lost key) or when the token expired before
it was used.

1. Select the proxy's key button.
2. For an enrolled proxy, confirm with **New token**. Its current key stops working at once, and the repositories it
   holds are offline until it enrolls again.
3. Run the new command on the proxy, as when you added it.

For a host agent on a Hyper-V host, select **Install host agents** under **Sources → Virtualization** instead: it gives
an offline host agent a new token and installs it again.

## Remove a proxy

1. Remove the repositories the proxy holds and the libraries that use it, and then its repository disks.
2. Select the proxy's **Remove** button and confirm with **Remove**. Its agent can no longer connect. The console
   refuses while the proxy has disks open for a running session.
3. Uninstall the agent on the machine. On Windows, run `backdafuckup-proxy.exe uninstall`. On Linux:

   ```bash
   sudo systemctl disable --now backdafuckup-proxy
   sudo rm -rf /opt/backdafuckup-proxy /etc/backdafuckup-proxy \
     /etc/systemd/system/backdafuckup-proxy.service /etc/systemd/system/backdafuckup-proxy.service.d
   sudo systemctl daemon-reload
   ```

A [managed proxy VM](vsphere.md#managed-proxy-vms) needs none of this: **Remove** powers off and deletes its VM in the
vCenter as well.

A host agent on a Hyper-V host stays when you remove its Hyper-V connection. Without it, the VMs of its host can no
longer be backed up or restored; remove it only when the host leaves backdafuckup. The program is in
`C:\Program Files\backdafuckup Proxy`.

## When a proxy is offline

- Check the service on the proxy: `journalctl -u backdafuckup-proxy` on Linux, `%ProgramData%\backdafuckup-proxy\proxy.log`
  on Windows. The log names the server address and the error.
- Check that the proxy reaches the backup server on TCP 9555.
- **Last contact** shows when and from which address the proxy last connected.

vSphere backups that need the proxy use another one that sees the same datastores, or fail. A Hyper-V host or cluster
needs the host agent of every host: while one is offline, its backups, restores and rescans fail and name the nodes
without an agent. An instant recovery needs only the agent of the host it runs on. See also
[Troubleshooting](troubleshooting.md).
