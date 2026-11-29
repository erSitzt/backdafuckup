---
routes: [/restore-cluster/{SessionId:guid}]
manual: kubernetes-restore#restore-a-whole-cluster
---
# Restore cluster

The cluster-scoped objects of a whole-cluster job's run first, then the namespaces you choose, into the cluster that was
backed up or another one.

## Restore operator
- Choose the **Cluster** and map the StorageClasses it lacks under **Goes into**.
- Under **Namespaces**, clear those you do not want; **To look at** lists each namespace's problems and warnings.
- A namespace marked **from** with a date comes from an older restore point, because its backup failed in this run.
- Webhook configurations are listed in the log, not created. The target needs the current setup manifest with the
  restore role.
