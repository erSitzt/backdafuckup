---
routes: [/files/{RestorePointId:guid}]
manual: file-restore#open-a-restore-point
---
# Restore files

The volumes and folders of a restore point, read straight from the backup. Download files, or restore them into the VM
or onto a network share.

## Everyone
- Select a volume or folder on the left, or a folder in the list, to open it. A greyed-out volume cannot be read; hover
  over it for the reason.
- The browser closes after a while without use, when you select **Close**, and when you leave the page.

## Restore operator
- Tick files and folders, then **Download** (one file) or **Download ZIP** (several or folders).
- **Restore…** copies the selection to a network share, or back into the VM through its guest agent (Windows) or over
  SSH (Linux).
- **Keep existing files and restore as RESTORED-\<name\>** never overwrites a file on the target.
- With the role on an object group, files go back only into the VM or computer through its agent, or as a download.
