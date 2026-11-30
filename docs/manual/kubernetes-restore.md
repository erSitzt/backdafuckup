---
audience: [restore-operator]
group: restore
order: 70
---
# Restore Kubernetes namespaces

From a namespace's [restore point](glossary.md#restore-point) you restore the whole namespace, single apps, single
[PVCs](glossary.md#pvc), single objects, or files of a volume, into the same cluster or another one. From a run of a
whole-cluster job you restore the whole cluster.

You need:
- the Restore operator role for everything. A role on an object group does not reach namespaces;
- a setup manifest with the restore role in the target cluster (**With the restore role**, see
  [Kubernetes clusters](kubernetes.md)). Without it, the cluster refuses to create objects;
- for a restore into another cluster: that cluster added under **Sources → Kubernetes Clusters**, with the mover image in
  a registry it can pull from.

## Choose what to restore

1. Open **Backups & Restore** and find the namespace (see [Find a restore point](restore.md#find-a-restore-point)).
   Select **Kubernetes namespaces** above the list to see only namespaces.
2. Select **Restore** on the namespace's row for its newest restore point, or expand the row and select **Restore** on an
   older one.
3. Choose what to restore:
   - **Namespace, apps or PVCs**: see [Restore a namespace, apps or PVCs](#restore-a-namespace-apps-or-pvcs);
   - **Files and folders of a PVC**: see [Restore files of a PVC](#restore-files-of-a-pvc);
   - **Objects: compare and pick**: see [Compare and restore single objects](#compare-and-restore-single-objects).

To restore a whole cluster, expand the entry "Cluster-scoped objects" of the whole-cluster job, select **Restore** on a
restore point and then **Whole cluster from this run** (see [Restore a whole cluster](#restore-a-whole-cluster)).

## Restore a namespace, apps or PVCs

1. Choose **Namespace, apps or PVCs** in the restore menu.
2. Under **What to restore**, choose **Whole namespace**, **Apps and workloads** or **Single PVCs**, and select what
   you want (see below).
3. Under **Where**, choose the **Cluster** and the **Target namespace**. The target namespace is created when it does
   not exist.
4. To overwrite objects that exist, turn on **Replace objects that exist with their state in the restore point**.
   Otherwise they are left as they are.
5. Check **Volumes in the target**: the StorageClass each PVC goes into, how its data comes back, and the problems and
   warnings listed below the table.
6. Select **Start restore**. The console opens the restore's session.

![Restoring a namespace: the whole namespace, apps and workloads, or single PVCs, into the cluster it came from or another one](images/namespace-restore.png)

At the top, the page shows the restore point: its time, job, cluster, how many objects and how many PVCs with data it
holds, and its consistency. A note there says which pod volumes are in it and which are not (see
[Pod volumes](#pod-volumes)).

### What to restore

- **Whole namespace:** every object and the data of its PVCs. Objects that controllers make, such as the pods of a
  StatefulSet, are not restored; their owners make them again.
- **Apps and workloads:** pick workloads, grouped by their app (the `app.kubernetes.io/instance` label, else the Helm
  release, else the `app.kubernetes.io/name` label). **Brings along** shows what each workload needs and gets with it:
  - the ConfigMaps and Secrets of its volumes and environment, and its pull secrets;
  - its ServiceAccount, with the Roles and RoleBindings that name it;
  - its PVCs with their data;
  - the Services that select its pods and the Ingresses to them;
  - its HorizontalPodAutoscaler and PodDisruptionBudgets.
- **Single PVCs:** pick PVCs with data. In the original namespace each one comes back next to the original under a new
  name (**Restore as**, for example `data-restored`); in another namespace under its own name. Its workload is not
  changed. To overwrite the originals, see [Replace PVCs in place](#replace-pvcs-in-place).

### What comes back, and how

- Objects are restored in a fixed order: CRDs, the namespace, StorageClasses, PVCs, Secrets, ConfigMaps,
  ServiceAccounts, roles, Services, custom resources, workloads. They are restored without the fields the cluster sets
  itself (uid, status, owner references and the like).
- What the cluster makes itself is not restored: ServiceAccount tokens, the `kube-root-ca.crt` ConfigMap and the default
  ServiceAccount.
- In another namespace, RoleBindings to the namespace's ServiceAccounts follow the new name.
- PVCs with data get new volumes. A PVC with data must not exist in the target namespace: the restore stops before
  anything is written. Delete such PVCs first (and stop their workloads), restore into another namespace, or restore
  single PVCs under new names.
- Volume data is written into a new volume on the original StorageClass and handed to the PVC through a snapshot.
  This needs the class's [VolumeSnapshotClass](glossary.md#volumesnapshotclass); on vSphere it costs one more full copy
  of the volume. A PVC may take up to 6 hours to be bound.
- A restore that does not complete removes what it created: a namespace it created, with everything in it; otherwise
  each object it created.

## Replace PVCs in place

This overwrites the data of existing PVCs with the restore point's. Their workloads stop for a short time.

1. Choose **Namespace, apps or PVCs** in the restore menu and then **Single PVCs**.
2. Select the PVCs.
3. Turn on **Replace the PVCs in place: their workloads are stopped for the swap and started again**.
4. Read the warning and type the namespace's name to confirm.
5. Select **Start restore**.

The restore writes the new volumes first, while the workloads still run. Then it scales the Deployments, StatefulSets,
ReplicaSets or ReplicationControllers that use the PVCs to 0, swaps the PVCs and scales the workloads back. If the server
fails during the swap, it scales them back when it starts again.

> [!WARNING]
> A pod of a DaemonSet or a Job, or a pod without a controller, that uses one of the PVCs stops the restore before
> anything changes. If Fleet or Argo CD manages the replicas, it may scale the workloads up during the swap.

## Restore into another cluster

Under **Where**, choose the other **Cluster**. backdafuckup then adapts what only the old cluster means.

StorageClasses: a StorageClass of the backup that the target does not have goes into the target's default class.
Under **Volumes in the target**, choose another class per StorageClass in **Goes into**. StorageClasses of the backup are
not created in another cluster.

How each volume comes back is shown in the column **Data**:
- **as a block volume**: the target class's CSI driver has a VolumeSnapshotClass (the one marked default, else the only
  one). The data comes back as described above.
- **as files**: any other class, for example NFS or local-path. A mover pod in the target receives the files, which
  backdafuckup reads from the backed-up volume. Only ext and XFS file systems can be read this way. Owners, modes and
  times come along.
- **no such class**: the class does not exist in the target. Choose another one.
- **objects only**: the PVC has no data in the restore point.

The files way loses some things: hard links become copies, sparse files are written in full, and extended attributes and
ACLs stay behind. On an NFS export that maps root to nobody (`root_squash`), owners cannot be set; the session says so
once, and the files belong to the export's user.

Volumes that were backed up file by file always come back as files, also into the same cluster: as a new volume of the
PVC's size, or larger when the files need more. FIFOs and device files are left out with a warning.

The preview below the table covers what you chose. Before anything is written, it lists what stops the restore, and
it warns about:
- owners on NFS, and what the files way loses;
- CRDs whose operators are not part of the restore;
- priority, runtime and Ingress classes that the target lacks;
- pods pinned to nodes of the old cluster;
- Ingress hosts whose DNS still points to the old cluster.

Left out in another cluster:
- finalizers;
- what the source cluster's platforms made, and the labels and annotations they set for themselves, for example
  Rancher's project RoleBindings and project fields (see [Platforms](kubernetes.md#platforms));
- objects of an API that a platform installs, when the target does not have that API (named in the preview and the log);
- a Service's `loadBalancerIP` and `externalIPs`;
- static PersistentVolumes, for example of an NFS export: their PVCs get new volumes, so that the two clusters do not
  share the data.

## Restore a whole cluster

A run of a whole-cluster job has a restore point "Cluster-scoped objects" and one restore point per namespace. From it you
restore the cluster-scoped objects and then the namespaces you choose, into the cluster that was backed up or another one.

1. In **Backups & Restore**, expand the entry "Cluster-scoped objects" of the job.
2. Select **Restore** on the run you want and then **Whole cluster from this run**.
3. Under **Where**, choose the **Cluster**. Turn on **Replace objects that exist with their state in the run** to
   overwrite objects that exist.
4. Map the StorageClasses under **Goes into** if the target lacks some.
5. Under **Namespaces**, clear the namespaces you do not want. All are selected at first. **To look at** shows each
   namespace's problems and warnings, as the namespace restore previews them.
6. Select **Restore the cluster**.

The restore runs in this order:
1. It checks that the cluster's account may bind and escalate roles. Without that right, apply the current setup
   manifest with the restore role.
2. CRDs, and it waits until the cluster accepts them.
3. ClusterRoles, ClusterRoleBindings, the classes, then the cluster-scoped objects of the CRDs.
4. Each namespace, as a task of its own.

Not created:
- objects that exist, unless you replace them;
- a StorageClass that the map replaces;
- a second default StorageClass, IngressClass or VolumeSnapshotClass, or a second global default PriorityClass;
- VolumeSnapshotClasses, when the target does not offer volume snapshots (its volumes then come back as files);
- webhook configurations. With an old CA they could block the whole cluster. They are listed in the log with the
  services they call; their operators make them again once their namespaces are back.

A namespace whose backup failed in that run comes from its newest older restore point. The list marks it with **from**
and the date of that restore point, and the log warns about it.

If the cluster-scoped step fails (no right to bind roles, an unreadable restore point, the cluster out of reach), the
namespaces are not restored. Single objects that fail are warnings: the namespaces follow, and the session ends with
**Warning** at least.

## Compare and restore single objects

1. Choose **Objects: compare and pick** in the restore menu. The page lists the objects of the restore point.
2. Select **Compare with the cluster**. Each object is now **same**, **changed**, **deleted since** or **new since**.
   Filter the list with **Changed**, **Deleted since**, **New since** or **Same**, by **Kind**, or with
   **Filter by name**.
3. Select an object's name to see it **In the restore point** and **In the cluster now**, side by side. Secrets show
   their keys only.
4. Select the objects to restore. Objects made by their controller and objects that are only in the cluster cannot be
   selected.
5. To overwrite objects that exist, turn on **Replace objects that exist with their state in the restore point**.
6. Select the restore button below the list. It says how many objects it restores, for example "Restore 3 object(s)".

![The objects of a namespace's restore point compared with the cluster: what changed, what was deleted since and what is new](images/namespace-objects.png)

The objects come back exactly as they were stored, into the namespace of the restore point, without what they need.
PVCs with data come back only when they do not exist; otherwise restore them with **Single PVCs**. To bring a workload
with everything it needs, use **Apps and workloads** instead.

A change of the deployment revision annotation or of a PVC's volume name does not count as a change.

## Restore files of a PVC

1. Choose **Files and folders of a PVC** in the restore menu.
2. Choose a volume on the left and browse to the files and folders. Select them in the list.
3. To download them, select **Download** (one file as it is, several as a ZIP file).
4. To write them back, select **Restore…** and choose a target:
   - **Back into the PVC**, followed by the PVC's name: the default;
   - **Copy to a network share (SMB)**: as for VMs, see [Files and folders](file-restore.md).
5. For the PVC, choose **Original location** or **Another folder in the PVC** and its **Folder in the PVC**.
6. Choose **Replace existing files** or **Keep existing files and restore as `RESTORED-<name>`**.
7. Leave **Restore owner and group from the backup** on, or turn it off to give each item the owner and group of the
   folder it goes into.
8. Select **Restore**. The session log lists every item that could not be written.

The file browser reads ext4 or XFS file systems that fill the whole volume. A volume backed up file by file is browsed
from its own file list, whatever its file system was.

How the files are written: a mover pod starts in the PVC's own namespace and mounts the PVC next to the workload, on
the node of the pods that use it (for ReadWriteMany anywhere). The workload keeps running. Each file is written under a
temporary name and replaces the old one only when it is complete, with its owner, mode and times. Nothing is written
through a symbolic link or outside the volume. File modes come from the backup.

These restores are refused before anything is created; download the files instead:
- the namespace enforces the Pod Security level "restricted" (the mover pod runs as root with the rights to set owners);
- the PVC is a block volume;
- the PVC is ReadWriteOncePod and in use. Scale the workload to 0 for the restore, or download the files.

> [!NOTE]
> On nodes whose SELinux policy gives every pod its own label, the mover pod is denied access to the volume. Download the
> files there.

## Pod volumes

Pod volumes that are not PVCs, such as emptyDirs, come back as files only. If the restore point holds them, its volume
list in **Files and folders of a PVC** has them too. Restore them with **Into a PVC of the namespace (mover pod)**:
name a **PVC** of the namespace and a **Folder in the PVC**. The PVC has to be bound. You can also download them or
copy them onto a share.

A namespace restore starts the pods with empty pod volumes, because an emptyDir lives only as long as its pod.
backdafuckup does not change the workloads. The note at the top of **Namespace, apps or PVCs** names the pod volumes
whose files are in the restore point, and those that are not.

What containers wrote into their own file systems is never backed up.
