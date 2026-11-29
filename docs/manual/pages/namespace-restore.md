---
routes: [/restore-namespace/{Id:guid}]
manual: kubernetes-restore#restore-a-namespace-apps-or-pvcs
---
# Restore namespace

Bring a namespace's objects and the data of its volumes back, into the cluster it was backed up from or another one.

## Restore operator
- **What to restore:** the **Whole namespace**, **Apps and workloads** with everything they need, or **Single PVCs**.
- **Where:** choose the **Cluster** and the **Target namespace**; a namespace that does not exist is created.
- **Volumes in the target** shows how each PVC comes back (**as a block volume** or **as files**) and what stops the
  restore. Map StorageClasses the target lacks under **Goes into**.
- A PVC with data that exists in the target stops the restore. Restore **Single PVCs** under new names, or turn on
  **Replace the PVCs in place**.
