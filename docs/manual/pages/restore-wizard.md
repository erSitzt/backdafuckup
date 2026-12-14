---
routes: [/restore/{Id:guid}]
manual: restore-vm#restore-to-a-new-location
---
# Restore Entire VM

Restores a whole VM from a restore point, over the original or as a new VM, in four steps: mode, target, network and a
summary. For a physical computer the first step is its hardware.

## Everyone
- The dots at the top go back to earlier steps. Nothing happens before **Restore** on the summary.
- A warning under a step says what is still missing; **Next** waits until it is fixed.

## Restore operator
- **Restore to a new location or with different settings** creates a copy next to the original; leave **Generate new
  MAC addresses (recommended when the original VM still exists)** on and keep the copy off the network while the
  original runs.
- **Restore to the original location** replaces a VM that still exists only if you tick the option to replace it; the
  old VM is shut down and renamed, and its jobs then back up the restored VM.
- Need it running at once? The link **Instant recovery** in the first step runs the VM straight from the backup.
- With the role on an object group, the VM goes back only into the pool, vCenter or Hyper-V connection it was backed up
  from.
