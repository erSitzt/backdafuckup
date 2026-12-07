---
routes: [/k8s-objects/{Id:guid}]
manual: kubernetes-restore#compare-and-restore-single-objects
translated-from: 3a26520478ef
---
# Kubernetes Objects

Die Objekte des Restore-Points eines Namespaces: Vergleichen Sie sie mit dem Namespace, wie er jetzt ist, sehen Sie sich
einzelne Objekte an und stellen Sie die gewählten genau so wieder her, wie sie waren.

## Restore operator {#restore-operator}
- **Compare with the cluster** markiert jedes Objekt als **same**, **changed**, **deleted since** oder **new since**; die
  Knöpfe über der Liste zeigen jeweils nur einen Zustand.
- Wählen Sie den Namen eines Objekts, um es **In the restore point** und **In the cluster now** zu sehen. Secrets zeigen
  nur ihre Schlüssel.
- Wählen Sie Objekte aus und wählen Sie den Restore-Knopf unter der Liste.
  **Replace objects that exist with their state in the restore point** überschreibt Objekte, die existieren.
- PVCs mit Daten kommen nur zurück, wenn sie nicht existieren. Um einen Workload mit allem zurückzuholen, was er braucht,
  verwenden Sie stattdessen **Namespace, apps or PVCs** im Restore-Menü.
