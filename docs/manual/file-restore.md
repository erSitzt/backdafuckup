---
audience: [restore-operator]
group: restore
order: 40
---
# Files and folders

This chapter is for restore operators who bring back single files and folders from a restore point of a VM or a
computer: as a download, onto a network share, or back into the machine.

You need the Restore operator role. With Restore operator on an object group, you can download files and restore them
back into a VM or computer of the group through its guest agent; shares and SSH need the global role.

For a restore onto a share or over SSH you also need an account under **Administration → Credentials**, which an
administrator adds (see [Credentials](credentials.md)).

## Open a restore point

1. [Find the restore point](restore.md#find-a-restore-point) and select **Restore**.
2. Select **Files and folders**. The page **Restore Files** opens the restore point. This takes a moment: the server
   reads the partitions and file systems.
3. Select a volume on the left. The list on the right shows its content.
4. Select a folder in the list or in the tree to open it. The arrow and the path above the list lead back up.

A long folder shows its first entries; **Show more** loads the next ones.

Nothing is mounted or started to do this, and the backup is never changed. Drive letters and mount points come from the
backup itself, also for restore points taken without the agent.

> [!NOTE]
> In a [crash-consistent](glossary.md#crash-consistent) restore point the newest changes before the snapshot can be
> missing. The browser shows a hint.

## What the browser can read

- File systems: NTFS, FAT, ext2, ext3, ext4 and XFS, on MBR and GPT partitions and on linear LVM volumes, also
  across several disks.
- Not readable: BitLocker and LUKS volumes of VMs, ReFS, Btrfs, Storage Spaces, dynamic disks, and striped or thin
  LVM volumes. The browser lists such a volume greyed out; hover over it to see why.
- Computers: BitLocker volumes of a physical computer are readable, since the agent backs them up through the
  unlocked volume. A folder backup of a computer shows each backed-up volume as its drive, for example `C:\`.

## Changed files

For a volume read file by file (a computer's folder backup, a Kubernetes volume), **Changed files** lists the files
whose content differs from the previous restore point of the same job: new, changed and removed ones, with the counts.
Select a new or changed file to open its folder with the file ticked. A file whose times changed but whose content did
not is not listed. The list is worked out from the two restore points when you open it; nothing extra is stored.

## Files that belong together

Some files are only complete with others beside them. When you tick one of them, the browser offers to add the others
from the same folder:
- a registry hive (`NTUSER.DAT`, `UsrClass.dat`): its `.LOG1` and `.LOG2` files and its transaction files
  (`{…}.TM.blf`, `….regtrans-ms`);
- a SQLite database: its `-wal`, `-shm` and `-journal` files.

Restored without them, the file may lack its newest changes. Select **Add them** to tick them too.

## Download files

1. Tick the files and folders you want.
2. For one file, select **Download**. For several, or for folders, select **Download ZIP**.

One file downloads as it is. Several files or folders download as one ZIP file:
- It keeps modification times, the Windows attributes read-only, hidden and system, and Unix permissions. Files over
  4 GiB work.
- Symbolic links, junctions, special files and files whose content cannot be read correctly (deduplicated,
  EFS-encrypted, cloud placeholders) are left out. The ZIP lists them with the reason in `_backdafuckup-skipped.txt`.
- Names that could leave the target folder when extracted get `_` instead of the dangerous part.

If a file cannot be read in the middle of a download, the download breaks off and is reported as failed instead of
saving a short file. The session log names the file.

## Copy files to a network share

1. Tick the files and folders.
2. Select **Restore…**.
3. Select **Copy to a network share (SMB)**.
4. Enter the **Folder on the share**, for example `\\fs01.example.com\restore\alice`. Missing folders are created, and
   the selected items go directly into this folder.
5. Choose the **Account for the share**: a Windows credential (`DOMAIN\user`) with write access to the folder.
6. Choose **Replace existing files**, or **Keep existing files and restore as RESTORED-\<name\>**.
7. Select **Restore**.

A message confirms the start; **Show session** opens its progress.

What you should know:
- The backup server connects to the share itself, on port 445 (SMB 2 or 3).
- With **Keep existing files and restore as RESTORED-\<name\>**, a file whose name exists is written as
  `RESTORED-<name>`, then `RESTORED-<name> (2)`. Folders are merged in both modes.
- Kept: the content, modification and access times, the creation time of Windows files, and the attributes read-only,
  hidden, system and archive.
- Not kept: permissions, owners, alternate data streams and Linux permission bits. Hard links become separate copies.
- Left out and reported: links, special files, files whose content cannot be read correctly, and Linux names that
  Windows does not allow.
- Every file is written under a temporary name and renamed when complete. A failed file never leaves half a file behind.
- A link or junction on the share is never written through.

DFS namespaces: a path such as `\\corp.example\dfs\Exchange` works. The server asks a domain controller and the
namespace servers where the link points, and restores directly to that share; the session log shows each step. Use the
full DNS name of the domain: a short name such as `\\corp\dfs` does not resolve on a Linux backup server.

## Restore files into a Windows VM or computer

The files go back through the guest agent in the VM or on the computer of the restore point.

1. Tick the files and folders.
2. Select **Restore…**.
3. Select **Back into the VM** (the option ends with "(guest agent)"). A line below says whether the agent is online.
4. Choose **Original location** (the folder the files came from), or **Another folder in the VM** and enter the
   **Folder in the VM**, for example `D:\Restore`.
5. Decide on **Restore owner and permissions from the backup**. It
   is on for the original location and off for another folder, where local accounts and inheritance may not fit.
6. Choose **Replace existing files**, or **Keep existing files and restore as RESTORED-\<name\>**.
7. Select **Restore**.

What you should know:
- The agent must be online and recent enough to restore files; it updates itself after a server update. If it is
  offline, start the VM, or download the files instead.
- **Original location** is not available for a volume that had no drive letter in the backup.
- Every file is written under a temporary name next to its target and replaces the old file only when complete. The
  server checks each written file against what it sent.
- Files in use in the VM fail one by one and are listed; the rest goes on.
- The agent never writes through links or junctions, into its own folder, or outside the chosen location. Only local
  fixed volumes are accepted.
- Symbolic links and junctions of the backup, alternate data streams and the sparse flag are not restored yet. Hard
  links become separate copies.
- The audit list (SACL) of files is not restored.

## Restore files into a Linux VM over SSH

You need the global Restore operator role and a Linux credential: `root`, or an account that may use `sudo` (with its
sudo password in the credential if sudo asks for one).

1. Tick the files and folders.
2. Select **Restore…**.
3. Select **Back into the VM** (the option ends with "(SSH)").
4. Leave **Address of the VM** empty to use the addresses the guest tools report, or enter one. Check the **SSH port**.
5. Choose the **Linux account**.
6. Choose **Original location** (the mount point from the backup plus the folder), or **Another folder in the VM** and
   enter the **Folder in the VM**, for example `/srv/restore`.
7. Decide on **Restore owner and group from the backup**.
8. Choose **Replace existing files**, or **Keep existing files and restore as RESTORED-\<name\>**.
9. Select **Restore**.

What you should know:
- The files are first uploaded into a folder under `/var/tmp` in the VM. The selection must fit there; the free space
  is checked first.
- Then they are put in place as root, each one replacing the old one only when complete, with mode, times, owner and
  group, the SELinux label where SELinux is on, and symbolic links. The upload folder is removed at the end.
- **Original location** is not available for a volume without an entry in the backup's `/etc/fstab`.
- Nothing is written through a symbolic link on the target or outside the chosen location.
- ACLs, extended attributes and file capabilities are not restored. Hard links become separate copies.

> [!NOTE]
> The first connection trusts the VM's SSH host key. Later connections must present the same key, or they fail and show
> both fingerprints. After you reinstall a VM, an administrator removes its old key under
> **Administration → Credentials**, **Known SSH hosts**.

## Files of Kubernetes volumes

For a restore point of a Kubernetes namespace, the menu offers **Files and folders of a PVC**. The browser works the
same way, and the files can go back into a PVC. See [Restore Kubernetes namespaces](kubernetes-restore.md).

## Follow a restore

Every restore is a session of the kind File restore under **History**, with its progress and one line per problem.
- It ends with a warning when something was left out.
- It stops early when the connection to the share is lost, or after many errors in a row, for example when the share is
  full.
- **Stop** keeps what was restored so far. For a restore into a Windows VM, the agent finishes the current file first.
- A restore uses its own copy of the restore point, so it goes on when you close the browser.
- Only a few file restores run at the same time; the [configuration reference](configuration.md) has the number.

## Close the browser

Select **Close** when you are done, or leave the page. The browser also closes after 30 minutes without use (by
default), and when the backup service restarts. Only a few browsers can be open at the same time.

While a browser is open, its restore point is not deleted and its repository cannot be removed.

Every opened browser is a session of the kind File browser under **History**. Its log shows who opened which restore
point, every download and every restore started from it. **Stop** on that session closes the browser.
