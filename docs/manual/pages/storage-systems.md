---
routes: [/infrastructure/storage-systems]
manual: storage-systems#add-a-storage-system
---
# Storage Systems

Storage arrays whose snapshots backups read from, with their volumes, the proxies' access and the options.

## Everyone
- Next to an array's name is its type (today HPE Alletra Storage MP B10000; see the manual for the supported types).
- The line under an array's name says whether backups use it now, and if not, why.
- **Proxy access (iSCSI)** shows for each proxy the host object that lists it and whether it reaches the array's iSCSI
  addresses.

## Operator
- **Test** signs in to the array again; **Refresh mapping** reads its volumes and their datastores again.

## Administrator
- **Add storage system** connects an array: its type, address, certificate and account.
- **Use** turns on a volume for snapshots; **Experimental readers** under **Options** must be on as well.
- **Create host object…** shows the change first, as a REST call and as a CLI line, and creates it only with
  **Create on the array**.
- **Turn back on** switches on a reader that a difference switched off; the next backups run in verify mode.
