---
routes: [/infrastructure/proxies]
manual: proxies#add-a-linux-proxy
---
# Backup Proxies

Machines that read and write disks for the backup server: vSphere proxy VMs, servers with SAN access, and proxies that
hold repositories or tape drives.

## Everyone
- **Can** shows what each proxy can do. **SAN:** with a number means settings are missing for backups from storage
  snapshots; the list under the row says which.
- The iSCSI initiator name under a proxy's row goes into its host object on each storage array.

## Administrator
- **Add proxy** creates an install token and shows the command to run on the proxy machine (Linux or Windows).
- **Repository disks** makes a blank LUN of your storage into a disk for repositories on the proxy.
- **Only when named** keeps a proxy for the jobs that name it; **Tape on** lets it serve its tape drives.
- The key button creates a new install token; the proxy's current key stops working until it enrolls again.
