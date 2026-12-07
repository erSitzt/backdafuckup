---
routes: [/restore-namespace/{Id:guid}]
manual: kubernetes-restore#restore-a-namespace-apps-or-pvcs
translated-from: 810006bc3007
---
# Restore Namespace

Holen Sie die Objekte eines Namespaces und die Daten seiner Volumes zurück, in den Cluster, aus dem er gesichert wurde,
oder in einen anderen.

## Restore operator {#restore-operator}
- **What to restore:** der **Whole namespace**, **Apps and workloads** mit allem, was sie brauchen, oder
  **Single PVCs**.
- **Where:** Wählen Sie den **Cluster** und den **Target namespace**; ein Namespace, den es nicht gibt, wird angelegt.
- **Volumes in the target** zeigt, wie jeder PVC zurückkommt (**as a block volume** oder **as files**) und was den
  Restore verhindert. Ordnen Sie StorageClasses, die dem Ziel fehlen, unter **Goes into** zu.
- Ein PVC mit Daten, der im Ziel existiert, verhindert den Restore. Stellen Sie **Single PVCs** unter neuen Namen wieder
  her, oder schalten Sie **Replace the PVCs in place** ein.
