---
routes: [/instant-recovery]
manual: instant-recovery#start-an-instant-recovery
---
# Instant Recovery

VMs and computers that run straight from a restore point. Move them to production storage while they run, or stop them.

## Everyone
- **Written** shows what a VM has written into the backup server's overlay, against its limit. On Hyper-V the
  overlays are on the host's storage instead.
- **Finished** lists the instant recoveries that were migrated, stopped or failed; **Session log** opens their log.

## Restore operator
- Start one from a restore point: **Restore** → **Entire VM** → the link **Instant recovery**, or for a computer
  **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)**.
- **Migrate** moves a running VM to a **Datastore**, an **SR** or a Hyper-V **Storage** while it runs; afterwards it is
  an ordinary VM. On Hyper-V the VM restarts once, for about a minute.
- **Stop** removes the VM: what it wrote is lost.
- Leave **Connect the NICs at power-on** off while the original VM may still run with the same addresses.

## Administrator
- If the page says instant recovery is off, turn on the NFS server in the backup server's configuration and let the
  hosts reach it on ports 111, 2049 and 20048. Hyper-V hosts need none of it: their host agent presents the disks.
