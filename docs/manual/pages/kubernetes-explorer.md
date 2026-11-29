---
routes: [/k8s-objects/{Id:guid}]
manual: kubernetes-restore#compare-and-restore-single-objects
---
# Kubernetes Objects

The objects of a namespace's restore point: compare them with the namespace as it is now, look at single objects, and
restore the ones you pick exactly as they were.

## Restore operator
- **Compare with the cluster** marks each object **same**, **changed**, **deleted since** or **new since**; the buttons
  above the list show one state only.
- Select an object's name to see it **In the restore point** and **In the cluster now**. Secrets show their keys only.
- Pick objects and select the restore button below the list.
  **Replace objects that exist with their state in the restore point** overwrites objects that exist.
- PVCs with data come back only when they do not exist. To bring a workload with everything it needs, use
  **Namespace, apps or PVCs** in the restore menu instead.
