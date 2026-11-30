---
routes: [/infrastructure/kubernetes]
manual: kubernetes#connect-a-cluster
---
# Kubernetes Clusters

The clusters whose namespaces are backed up, how the data of each volume is backed up, and the mover image the clusters
pull.

## Everyone
- Select a cluster to see its **Volumes**, **Namespaces**, **Pod volumes**, **Usage numbers** and **Platform**.
- **Backup of its data** shows for each PVC whether its data is backed up through a **snapshot**, as **files**, or not
  at all (**objects only**, with the reason).
- The column **Connection** shows whether the agent of a cluster behind an agent is online or offline.

## Operator
- **Rescan** reads the cluster's namespaces, volumes and platforms again.

## Administrator
- **Setup manifest** gives the YAML to apply in the cluster; **With the restore role** and **With the node agent** change
  what it holds. Then **Add cluster**, directly or through an agent.
- **Reach it through an agent** moves a directly connected cluster behind an agent; jobs and restore points stay.
- **Change token** gives a directly connected cluster a new ServiceAccount token; **Use direct access** brings a cluster
  behind its agent back to direct access.
- **Mover image** sets the registry the clusters pull the mover from; **Save and push** pushes it now.
- **Set platforms…** on the tab **Platform** and **Add Prometheus** on the tab **Usage numbers** correct detection and
  add sizes.
