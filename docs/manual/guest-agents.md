---
audience: [administrator, operator]
group: back-up
order: 18
---
# Guest agents and application-consistent backups

A VM snapshot on its own is [crash-consistent](glossary.md#crash-consistent): like a power failure. The backdafuckup
agent in a Windows VM makes backups [application-consistent](glossary.md#application-consistent). It asks Windows
([VSS](glossary.md#vss)) to freeze SQL Server, Active Directory, Exchange and the other VSS-aware applications while the
VM snapshot is taken. The same agent also runs SQL Server log backups, writes restored files back into the VM and backs
up [physical computers](computers.md).

You need the Administrator role to set up and install agents. An operator can test an agent.

## What the agent needs

- Windows Server 2016 or later, or Windows 10 or 11, for the standard build (it needs no runtime). Older systems, such as
  Windows Server 2012 R2, get a build for .NET Framework 4.8, which must be installed.
- The VM reaches the backup server over HTTPS, port 9555. The agent connects outbound only; nothing has to be opened in
  the VM. See [Requirements and network ports](requirements.md).
- For the installation from the console: the guest tools (XCP-ng or Citrix VM Tools, VMware Tools, the Hyper-V
  integration services) report the VM's addresses, and the VM accepts SMB (port 445) from the backup server.

The agent finds its VM by itself; there is nothing to map.

## Set the server address

The agents need an address under which they reach the backup server.

1. Open **Backup Infrastructure → Guest Agents** and expand **Settings**.
2. In **Address under which the guests reach this server**, enter the address, for example
   `https://backup01.example.com:9555/`. The VMs must be able to resolve and reach it.
3. Select **Save**.

The agents pin the server's own certificate (the hash of its public key), so the server's self-signed certificate works,
also after the server renews it with the same key. When the server uses a certificate from a certificate authority, the
page shows no pin; Windows then checks the certificate, so use one the VMs trust.

**Agent builds** lists the agent versions this server offers. Without a build, the agent cannot be installed.

## Install the agent from the console

1. Add a Windows administrator account under **Administration → Credentials** (see
   [Windows credentials](credentials.md#windows-credentials)).
2. Open **Backup Infrastructure → Guest Agents**.
3. Choose the **Pool**. The list includes the vCenters and Hyper-V hosts and clusters.
4. Turn on **VMs without agent** to list the VMs that have no agent yet, or type a name in **Filter VMs**.
5. Select the VMs.
6. Choose the **Windows credentials**.
7. Select **Install agent**. The session of the installation opens and shows each VM.

The server connects over SMB to the first address of the VM it reaches. It copies the agent into
`C:\Program Files\backdafuckup Agent`, creates the service `BackdafuckupAgent` and starts it. If the standard build does
not keep running, it installs the .NET Framework 4.8 build instead. An agent that is already there is replaced; if
copying fails, the old agent is started again, so the machine keeps an agent.

A backup job can do the same during its run: **Install the agent where it is missing, with** in its section
[Guest processing](backup-jobs.md#guest-processing). In vSphere VMs without a reachable SMB port, a job installs the agent
through VMware Tools (see [VMware vSphere](vsphere.md)).

### Accounts for the push installation

- Domain accounts in the local Administrators group work directly: `DOMAIN\user` or `user@domain`.
- Local accounts: User Account Control filters network logons of local administrators. Only the built-in
  `.\Administrator` works without changes. Other local accounts need the registry value `LocalAccountTokenFilterPolicy`
  set to 1, which weakens User Account Control.
- SMB signing works. If a policy blocks NTLM, use the setup package.

## Install with the setup package

The setup package installs the agent without the push installation: as a group policy startup script, or through your
software distribution.

1. On **Backup Infrastructure → Guest Agents**, select **Download setup**. You get a ZIP file with both builds,
   `agent.json` and `Install-Agent.cmd`.
2. Put the unpacked files where the computers can read them.
3. Run `Install-Agent.cmd` as administrator or as Local System, for example as a computer startup script.

On a computer that has the agent already, the script returns at once: the agent updates itself. To install it again,
run `Install-Agent.cmd --force`. This also moves the agent to another backup server: run the setup of that server with
`--force`, and the agent registers there with its enrollment secret.

> [!WARNING]
> The ZIP file contains the enrollment secret, with which a new agent registers with the server. Give only the computers
> that need it read access. **Renew secret** under **Settings** makes a new secret: existing setup packages stop working
> for new installations, and agents that are installed keep working.

## Check an agent

**Backup Infrastructure → Guest Agents** lists the VMs of the chosen pool with their agents: state, host name and
Windows version, build, VSS provider, addresses and last contact. The state is **online**, **offline**, **updating** (the
agent updates itself after a server update) or **not installed**.

To check that VSS works in a VM, select the test button in the agent's row (its tooltip begins with "Test VSS"). The
agent prepares, freezes for a moment and thaws, without a snapshot. The result and its log lines appear above the list.
You need the Operator role.

The restart button in the row of an online agent (its tooltip is "Restart agent") ends the agent; its Windows service
starts it again, and it connects again within seconds. Confirm with **Restart**. The agent refuses while it backs up,
restores files, publishes a restore point or runs a SQL Server or Active Directory job; the message says which. You
need the Administrator role.

The unlink button in the row (its tooltip begins with "Forget this agent") removes an agent from the server; confirm with
**Forget**. The agent's key stops working. The agent stays installed in the VM and registers again with the enrollment
secret. You need the Administrator role.

## How guest processing works

In the backup job, turn on **Application-consistent backups through the backdafuckup agent** in the section **Guest
processing** (see [Guest processing](backup-jobs.md#guest-processing)). With the method **VSS for every VM**, a backup of
a VM with the agent runs like this:

1. Before the snapshot, the agent collects what VSS knows: volumes, writers, and SQL Server databases with their files.
   This goes into the restore point; SQL Server and Active Directory restores use it.
2. Right before the VM snapshot, the agent starts a VSS backup. The applications write their data to disk and pause;
   the agent holds the writes.
3. The server takes the VM snapshot and thaws the guest right away. The session log shows how long the freeze, the
   snapshot and the hold took, and the state of each VSS writer.

> [!IMPORTANT]
> Windows holds the writes for at most 10 seconds. The VM snapshot must be done within that time. Otherwise the backup
> is crash-consistent and the session ends with a warning, or the VM fails if the job says so
> (**If the guest cannot be frozen**). On XCP-ng the disks of a VM are snapshotted one after another, so the time grows
> with the number of disks. The session log shows the time of every snapshot.

What keeps the snapshot short:
- fewer disks in the snapshot: leave disks without backup value out in the job's settings of the VM, or mark them with
  `[NOBAK]` (see [Leave disks out of backups](xcp-ng-pools.md#leave-disks-out-of-backups));
- one snapshot per storage at a time, the default (see
  [One snapshot per storage at a time](xcp-ng-pools.md#one-snapshot-per-storage-at-a-time)).

For VMs with SQL Server 2022 or later, the SQL Server snapshot is not bound to the 10 seconds; see the next section.

The VSS backup is a copy-only backup. SQL Server backup chains of other products (differential base, log backups) stay
untouched, and logs are not truncated. Domain controllers are the exception: they get a full VSS backup, so that Active
Directory records it (see [Active Directory](active-directory.md)).

### Volumes that are not in the backup

Two kinds of volumes are not in a VM's restore point:
- **iSCSI disks inside the VM:** a disk that Windows in the VM connects itself with its iSCSI initiator is not a disk of
  the VM, so the VM snapshot does not contain it.
- **Disks left out of the backup:** disks the job leaves out (see [Settings per VM](backup-jobs.md#settings-per-vm)),
  disks marked `[NOBAK]`, and vSphere disks that cannot be snapshotted (independent disks, raw device mappings). The
  server names them to the agent, which finds their volumes by the disks' ids: on XCP-ng the VDI's uuid, on vSphere the
  disk's UUID. vSphere gives a guest these ids only with `disk.EnableUUID = TRUE` in the VM's advanced settings, which
  takes effect at the VM's next power cycle. Without them, the session warns that the agent cannot tell which volumes
  lie on the disks left out.

The agent leaves such volumes out of VSS, so they cannot hold up the freeze. The session log names them after **left out
of VSS and not in the backup**.

SQL Server databases with files on such a volume are not in the restore point:
- the session ends with a warning for each of them;
- they do not go into the SQL Server catalog;
- the SQL Server snapshot leaves them alone, so SQL Server's backup history records no backup of them.

Back them up another way, or move their files to a disk the backup contains.

## The SQL Server snapshot

When the VM snapshot takes longer than VSS allows, choose the method **SQL Server snapshot where SQL Server 2022+ runs,
VSS for all other VMs** and a **SQL Server account** in the job. For VMs with SQL Server 2022 or later, the agent then
uses SQL Server's own snapshot backup instead of the VSS freeze:

1. VSS only collects what it knows (databases, files, volumes) and ends right away.
2. The agent suspends the writes of every user database, each on its own connection. Reads go on; writes wait. The
   session log says how many databases were suspended.
3. The server takes the VM snapshot. It is not bound to the 10 seconds of VSS.
4. The agent records the snapshot in SQL Server as a full backup of each database, which resumes the writes. The
   description of the backup goes into the restore point.

If the snapshot fails, the agent resumes the writes without recording anything. It also resumes them if the server does
not report the snapshot within 2 minutes; the limit is set in the [configuration reference](configuration.md). If the
agent stops or loses its connection to SQL Server, SQL Server resumes the writes by itself.

### SQL Server backup type

The job's **SQL Server backup type** decides how the snapshot appears in SQL Server's backup history:
- **Full backup (in the backup chain)**, the default for new jobs: a regular full backup. Log backups and differential
  backups build on it, also those of other tools. For a database in FULL or BULK_LOGGED recovery that never had a regular
  full backup, it starts the log chain. From then on only log backups free the transaction log, so the log grows until
  log backups run. The session ends with a warning that names such databases.
- **Copy-only backup (outside the backup chain):** changes nothing in the backup chains. Choose it for VMs whose SQL
  Server backups another tool takes with differential backups. Log backups of an existing chain can still be restored on
  top of it, but it does not start a chain.

With either type, the session warns about databases in FULL or BULK_LOGGED recovery with a log chain but no log backup
for more than a day, by any tool: their log grows. VSS backups are always copy-only (domain controllers: full), also for
VMs of this method that fall back to VSS.

### VMs that use VSS instead

If the agent cannot suspend a single database, the same backup uses the VSS freeze. The session log says why:
- the VM has no SQL Server, or only one older than 2022 (a note);
- the agent has not updated itself yet (a note);
- the SQL Server is 2022 or later, but no database could be suspended, for example for lack of rights (a warning).

A job can therefore hold SQL Servers and other VMs. If at least one database was suspended, the VM stays with the SQL
Server snapshot; databases of other instances in it (for example an older SQL Server next to SQL Server 2022) are then
crash-consistent, with the reason.

### What the SQL Server snapshot means

- The SQL Server databases are application-consistent; files outside SQL Server are crash-consistent. The restore point
  shows **crash-consistent** in grey and **SQL-consistent** in green when every database was recorded.
- The session ends with a warning if a database could not be suspended (offline, missing rights).
- The system databases (master, model, msdb) cannot be suspended. Back them up natively, for example with the job's
  **System databases (master, msdb, model)** backups (see
  [SQL Server backups (log chain)](backup-jobs.md#sql-server-backups-log-chain)).
- Writes wait as long as the snapshot takes. Applications with a short command timeout (often 30 seconds) may see errors
  meanwhile; a write whose client gave up is still committed afterwards. Keep the snapshot short as described above.
- The account is a Windows account or a SQL Server login that is `sysadmin` on the instances. The agent never stores it.
- SQL Server Express works too.
- SQL Server's service account writes a small metadata file into the instance's backup folder; the agent deletes it.

## Consistency of restore points

**Backups & Restore** shows the consistency of every restore point as a chip:

| Chip | Meaning |
|---|---|
| **application-consistent** (green) | The guest held its writes for the snapshot. Applications start as after a clean shutdown. |
| **crash-consistent** (grey) | Like after a power failure: what a backup without guest processing promises, or the files outside SQL Server with the SQL Server snapshot. |
| **crash-consistent** (orange, with a warning) | Less than the job promised: the guest could not be frozen, or the disks were captured one after another. The tooltip says why. |
| **SQL-consistent** (green) | Every SQL Server user database in the restore point is application-consistent. |
| "SQL 2/3 consistent" (orange) | Some databases are only crash-consistent; the SQL Server browser of the restore point says why. |
| **RAM** | A snapshot with memory. |
| **AD** | A domain controller. |

The system databases do not count for **SQL-consistent**. To find the restore points that are less consistent than
promised, set the filter **Consistency** to **Crash-consistent with a warning**.

## What the agent does in the guest

- Its folder is `%ProgramFiles%\backdafuckup Agent`, readable by SYSTEM and administrators only. It holds the program,
  `agent.json` (server address, pin, enrollment secret), the agent's own key and `agent.log`.
- The service `BackdafuckupAgent` runs as Local System and restarts after a failure. It registers its own VSS provider,
  which takes part only in backdafuckup's freeze; other backup products keep using the Windows provider.
- The agent keeps one HTTPS request open to the server and waits for tasks. It runs no commands or scripts the server
  sends: the server can only ask it for the tasks it is built for, such as freezing for a snapshot, SQL Server backups
  and restores, and restoring files. The only program it takes from the server is its own update.
- After a server update the agent downloads its new version, checks it and restarts. This never happens during a
  backup.

> [!IMPORTANT]
> A restore writes files into a VM through its agent, as Local System. Everyone with the Restore operator role, globally
> or on an object group that holds the VM, can do so. Give these roles accordingly (see
> [Users, roles and sign-in](users-and-roles.md)).

To remove the agent, run this in the VM as administrator:

```
"%ProgramFiles%\backdafuckup Agent\backdafuckup-agent.exe" uninstall
```

It removes the service, the VSS provider and the folder (the folder a few seconds after the command has ended).

## Microsoft Defender for Endpoint

To endpoint protection, the push installation looks like an attack: a file copied to an admin share, a service created
remotely and started as Local System. Running agents are not affected; they only connect outbound to the backup server.

What Defender may report:

| Report | Cause |
|---|---|
| "Suspicious service creation initiated remotely", "File dropped and launched from remote location", "Possible lateral movement" | The push installation itself: copy over SMB, remote service control. |
| "Suspicious file registered as a service" | The service `BackdafuckupAgent` is created on the first installation. |
| A malware verdict ending in `!ml` | No known malware: a machine-learning verdict for a program few computers have seen. Every new agent version has a new hash. |

### Prefer the setup package

The [setup package](#install-with-the-setup-package), run as a group policy startup script or through your software
distribution, avoids the remote behavior completely. Once installed, the agent updates itself from the server.

### Allow the agent files

An allow indicator for the agent's file hashes ends a malware verdict. The hashes change with every agent version.

1. Download the setup package and unpack it.
2. In PowerShell, in the unpacked folder, compute the hashes of the program files of both builds:

   ```powershell
   Get-ChildItem .\net10, .\net48 -File -Include *.exe, *.dll -Recurse | Get-FileHash -Algorithm SHA256
   ```

3. In the Defender portal, open *Settings → Endpoints → Indicators → File hashes*, choose *Add item*, and add each hash
   with the action *Allow*.

If your agent builds are signed with your own certificate, an indicator of the type Certificate replaces the hashes and
survives updates. Defender honors only certificates the computers trust: distribute the public certificate to Trusted
Publishers (and, for a self-signed certificate, to Trusted Root Certification Authorities) by group policy, and only
after you have decided to trust these builds. This also stops SmartScreen warnings.

### Tune the behavior alerts

Alert tuning rules can be created only in the portal.

1. Open an alert caused by the installation and choose *Tune alert*.
2. Keep the conditions narrow and combine them with AND: the folder `C:\Program Files\backdafuckup Agent\`, the service
   name `BackdafuckupAgent`, and where available the backup server as the remote device.
3. Use the action *Resolve alert*, so the alerts stay visible.

Do not tune remote service creation in general.

### Check what happened

In advanced hunting, this query lists the agent's files by account and source address:

```kusto
DeviceFileEvents
| where Timestamp > ago(7d)
| where FolderPath startswith @"C:\Program Files\backdafuckup Agent\"
| summarize Files = count(), Computers = dcount(DeviceId) by InitiatingProcessAccountName, RequestSourceIP
```
