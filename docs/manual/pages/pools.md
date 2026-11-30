---
routes: [/infrastructure/pools]
manual: xcp-ng-pools#add-an-xcp-ng-pool
---
# Virtualization

The XCP-ng / XenServer pools and VMware vCenters whose VMs are backed up. Expand one to see its trusted certificates.

## Everyone
- A pool or vCenter that cannot be reached shows the reason when you expand it.
- **Sources → Inventory** shows the VMs, storage and networks of each; its **Networks** tab shows which pool network has
  the NBD purpose.

## Operator
- **Rescan** reads the VMs, hosts, storage and networks again, for example after you created VMs.

## Administrator
- **Add pool or vCenter** connects a pool (the address of any host) or a vCenter. Check the certificate before you select
  **Trust certificate**.
- Backups of a pool read the disks over NBD: give a pool network the NBD purpose.
- vCenter backups need a backup proxy VM under **Backup Infrastructure → Backup Proxies**.
- **Change account** after a password change: the server signs in with it first; jobs and restore points stay.
- **Remove** keeps the restore points. A pool or vCenter that jobs still use cannot be removed.
