---
audience: [administrator, operator]
group: back-up
order: 16
---
# Physical computers

The backdafuckup agent also backs up the Windows computer it runs on: physical workstations and servers, or a VM on a
hypervisor that this server does not back up directly (Hyper-V, Proxmox and the like). It stores every fixed disk as an
image, so a restore point holds the whole computer. Or it backs up chosen folders, file by file.

You need the Administrator role to install agents, add computers and create computer jobs. Operators run the jobs and
watch them. The computers need:
- Windows Server 2016 or later, or Windows 10 or 11 (older systems need .NET Framework 4.8, see
  [What the agent needs](guest-agents.md#what-the-agent-needs));
- a network path to the backup server on TCP 9555 (see [Requirements and network ports](requirements.md));
- if the job's repository is on a backup proxy: a network path to that proxy on TCP 9556, so the data goes there
  directly, for whole computers and for folders (without it, the data goes through the backup server);
- for the installation from the console: SMB (port 445) and the admin share `ADMIN$` open to the backup server, and a
  Windows administrator account under **Administration → Credentials**.

## Install the agent on computers

1. Open **Sources → Computers**.
2. Under **Install the agent on computers**, enter the **Host names or addresses**, separated by commas or spaces, for
   example `pc-017, fs02.example.com`.
3. Choose the **Windows administrator**.
4. Select **Install**. The session of the installation opens.

The session copies the agent over SMB and waits until each agent reports to the server. A local administrator account
needs `LocalAccountTokenFilterPolicy` on the computer (see
[Accounts for the push installation](guest-agents.md#accounts-for-the-push-installation)).

Instead of the push installation, you can install the agent with the setup package, by group policy or software
distribution: see [Install with the setup package](guest-agents.md#install-with-the-setup-package). Endpoint protection
may report the push installation; see [Microsoft Defender for Endpoint](guest-agents.md#microsoft-defender-for-endpoint).

A computer appears in the list at its agent's first contact, marked "discovered". An agent in a VM of a connected pool or
vCenter is a guest agent; it is not listed here unless you add it.

## Add an agent's machine as a computer

Add an agent's machine by hand when its VM runs on a hypervisor that is not connected, or to test computer backups with a
VM.

1. Open **Sources → Computers**.
2. Under **Add an agent's machine as a computer**, choose the **Agent**.
3. Select **Add**.

The section appears only when there is an agent that is not a computer yet. A VM of a connected pool is still backed up
as a VM by its VM jobs.

## The list of computers

**Sources → Computers** lists each computer with its operating system, hardware, agent and last backup, and whether it
was discovered or added by hand.

- The agent is **online** or **offline**, with the time it was last seen. "updating" means the agent updates itself from
  the server; until then it cannot back up its computer.
- A computer stays the same when the agent is installed again or the computer is renamed: backdafuckup recognizes the
  Windows installation, so its restore points stay one chain.
- A computer without a backup has **New job for it** in its row.

## Back up computers

1. On **Sources → Computers**, select **New computer job**, or **New job for it** in a computer's row.
2. The job editor opens with **Computers** chosen. Follow [Create a backup job](backup-jobs.md#create-a-backup-job).
3. Under **Storage and processing**, choose what is backed up and how the computers are treated (see
   [Computer jobs](backup-jobs.md#computer-jobs)).

You can also create a computer job under **Backup Jobs** with **New job**, and choose **Computers** as what the job
backs up.

The sessions of computer jobs run beside those of VM jobs, so a run that waits for computers does not hold back the VM
jobs. How many computer sessions run at once is set in the [configuration reference](configuration.md).

### How a run works

1. The server asks the agent for a backup. The agent takes shadow copies of the computer's volumes with all VSS writers
   (SQL Server, Active Directory, the registry and others).
2. For each disk it reads the partition table, and each volume from its shadow copy. It reads only clusters in use;
   free clusters and the page, swap and hibernation files are stored as zeros.
3. It computes a hash of every chunk and offers the chunks to the server. The server asks only for chunks the repository
   does not have yet; the agent compresses and sends just those.
4. Once the restore point is saved, the agent completes the VSS backup and drops the shadow copies.

Every run therefore reads all data in use on the computer, but sends only what changed. The session log says "read in
full and compared by hash with the previous restore point". The agent reads one disk after the other.

### Repository on a backup proxy

If the job's repository is on a backup proxy, the agent sends the chunks of each disk straight to that proxy, on TCP 9556.
They do not pass the backup server. The server still gets the hashes, decides which chunks are sent, and saves the
restore point. The agent tries all addresses of the proxy at once. An address in one of the computer's own subnets
comes first. The session log names the proxy and the address for each disk, and for each volume of a folder backup.

If the agent cannot reach the proxy, or the connection breaks during a disk or a volume, the rest of the run goes
through the backup server. The session log shows a warning with each address and its error. The next run tries the proxy again.

Agents and proxies of an older version send through the backup server, and the session log says so. Update them under
**Guest Agents** and **Backup Proxies**. For a folder backup, an older agent sends the files' content through the
backup server even when it sends disks directly.

A folder backup takes shadow copies of only the folders' volumes and reads the folders file by file. A file unchanged
since the last run is not read again. Junctions and symbolic links are recorded with their target, not followed.
File permissions, attributes and alternate data streams are not kept.

### Known folders and OneDrive

A folder backup can name the known folders of every user profile: Desktop, Documents, Pictures, Downloads, Music,
Videos and Favorites. The agent looks up where each profile keeps them, as Windows does. A folder that OneDrive or a
policy moved is found in its new place, for example `C:\Users\alice\OneDrive - Contoso\Documents`.

- Every profile on the computer counts, also those of users who are not signed in. The agent reads their settings from
  a copy of their registry file, so a sign-in at that moment is not disturbed.
- The session log has one line per profile: where each folder is, "(OneDrive)" for one inside the profile's OneDrive
  folder, and the folders the profile does not have.
- A folder on a share (`\\server\…`) is not on the computer: the log warns and leaves it out. Back up the share on its
  file server instead. The same goes for a folder whose path names a variable the computer does not have.
- A profile whose settings cannot be read gets its default folders, with a warning.
- An older agent backs up only the job's further folders, and a job with known folders only fails until the agent is
  updated. The log says so; update it under **Guest Agents**.

Files that are only online, in OneDrive or other cloud storage ("Files On-Demand"), are left out: reading one would
download it to the computer. The session log counts them per volume, with their size and a few examples. Their content
is in the cloud already. Files kept on the computer ("Always keep on this device") are backed up as usual.

### How changes are found

- **Whole computer:** every run reads all data in use and compares it chunk by chunk with the previous restore point.
  Every change is found, whatever the files' times say.
- **Folders:** a file is taken over from the previous restore point only when its size, times, file ID and stamp are
  the same. The stamp is a digest of the file's record in the file system, read from the shadow copy. Windows writes
  some files without changing their times, for example the registry hives `NTUSER.DAT` and `UsrClass.dat` and their
  logs. Their record changes anyway, so they are read again.
  - On NTFS the stamp covers the file's whole record; on ReFS it is the file's change journal number.
  - FAT32, exFAT and other file systems keep no such record. Their files are compared by size and times only, and the
    session log shows a warning for the volume.
  - The first run of an agent of this version reads every file once, to take the stamps. So does a run after the
    volume's change journal was created anew. The session log says why.
  - For each volume, the session log counts the files read and why: new, changed, changed with the same size and times
    (with a few of their names), or on the always-read list.
  - An older agent compares size and times only. Update it under **Guest Agents**.
- **Always read:** some files are read on every run, whatever their times and stamps say.
  - The registry hives that Windows has loaded, with their `.LOG`, `.LOG1` and `.LOG2` files and their transaction
    files. The agent finds them in the system's list of loaded hives; there is nothing to set.
  - The files named under **Always read, one per line**. These are names or path ends with the wildcards `*` and `?`,
    as under **Leave out**. New jobs start with `*.ost`, `*.pst`, `*.sqlite` and `*.db`, the files mail programs and
    databases keep open. An empty list reads only the hives every run.
  - Their content is still stored only once: what is unchanged is deduplicated.
- **Read every file every (days):** every so many days (7 for new jobs) a run reads every file instead of taking
  unchanged ones over. It finds what no comparison sees, such as content written with its times set back. The session
  log says "every file is read (the periodic full read every 7 days, last …)". 0 turns it off. The first run after an
  update to this version reads every file once, as the restore points before it do not record their last full read.

### Computers that are off

A run waits a while for a computer that is off (**Wait for a computer that is off (minutes)**); after that, the
computer's task ends with a warning ("offline"). With **Back up a computer that was off as soon as it is online, until
the next run**, backdafuckup backs it up as soon as its agent is online again, until the next scheduled run, at most the
job's retries plus one more time. Such a run is a session of its own, started by "Catch-up". A computer switched off
just before the run counts as off too.

- **Also catch up a computer whose backup failed (a full disk, a lost connection):** the catch-up also backs up a
  computer whose last try failed for another reason, within the same number of tries. Off by default: the scheduled
  run already retries a failed computer (**Retries**), and an error that stays, such as a full disk, fails again.
- A try stopped with **Stop** is not caught up.

## Consistency

A computer's restore point is application-consistent when every VSS writer reports success. A failed writer makes it
crash-consistent with a warning; the session log names the writer. In a folder backup, a writer whose data also lies on
other volumes (SQL Server, for example) notes that in the log, and its files in the chosen folders are crash-consistent.

> [!WARNING]
> A BitLocker volume is read through the unlocked volume, so its data lies in the repository unencrypted. Protect the
> repository accordingly.

## Restore a computer

Open **Backups & Restore**, find the computer, and select **Restore** (see
[Find a restore point](restore.md#find-a-restore-point)):
- **Files and folders:** each volume appears as its drive, for example `C:\`. Download files, or write them back onto
  the computer through its agent. See [Files and folders](file-restore.md).
- **As a VM (XCP-ng, vSphere or Hyper-V):** a new VM in a pool, a vCenter or on Hyper-V, built from the computer's
  hardware; the computer itself is not touched. See [Restore an entire VM](restore-vm.md).
- **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V):** the computer runs as a VM straight from the backup. See
  [Instant recovery](instant-recovery.md).

A folder backup restores as files only. Restoring a computer as a VM needs the Restore operator role for everything; with
the role on an object group only, its files come back through **Files and folders**.

## Limits

- Windows only.
- Dynamic disks, Storage Spaces, removable media and mounted virtual disks are always left out, with a note in the log.
  USB disks are left out unless the job says otherwise.
