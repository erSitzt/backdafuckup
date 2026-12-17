---
audience: [administrator, operator]
group: back-up
order: 14
---
# Kubernetes clusters

backdafuckup backs up namespaces of Kubernetes clusters: their objects and the data of their volumes, or a whole cluster
at once. This chapter is for administrators who connect clusters and create jobs, and for operators who run and watch
them. How to restore is in [Restore Kubernetes namespaces](kubernetes-restore.md).

You need:
- the Administrator role to connect a cluster, set up the mover image and create jobs; the Operator role to rescan a
  cluster and run jobs;
- `kubectl` access to the cluster with the right to create namespaces, roles and bindings;
- a container registry that the backup server can push to and the cluster's nodes can pull from;
- a [repository](glossary.md#repository) for the backups.

## What is backed up

Each run of a job makes one [restore point](glossary.md#restore-point) per namespace. It holds:

- Every object of the namespace, Secrets included, and every custom resource. backdafuckup also keeps the namespace
  itself, the PersistentVolumes and StorageClasses of its [PVCs](glossary.md#pvc) and the CustomResourceDefinitions that
  have objects in it. Events, endpoints and leases are left out, because the cluster makes them again.
- The data of its PVCs, in one of three ways. The console shows which one applies to each PVC (see
  [Check what a cluster offers](#check-what-a-cluster-offers)):

  | Shown as | When | How the data is read |
  |---|---|---|
  | **snapshot** | The volume's CSI driver has a [VolumeSnapshotClass](glossary.md#volumesnapshotclass). | From a CSI snapshot, by a [mover pod](glossary.md#mover-pod). |
  | **files** | NFS, hostPath and local volumes; CSI volumes without a snapshot class when the [node agent](glossary.md#node-agent) runs. | File by file, while the volume is in use (see [Volumes without snapshots](#volumes-without-snapshots)). |
  | **objects only** | None of the above. | Not at all: the PVC comes back empty. The console names the reason. |

- Pod volumes that are not PVCs (for example emptyDirs), only when you ask for them, see
  [Pod volumes and container file systems](#pod-volumes-and-container-file-systems).

A job can also back up a whole cluster. It then adds one restore point "Cluster-scoped objects" per run, see
[Back up the whole cluster](#back-up-the-whole-cluster).

> [!IMPORTANT]
> A restore point holds the namespace's Secrets with their values. Protect the repository as you protect the cluster's
> own secrets. The console shows only the keys of a Secret, never its values.

## Before you start

| What | Needed |
|---|---|
| Volume snapshots | The snapshot CRDs and the snapshot controller (RKE2 ships both), the CSI driver's snapshotter, and a VolumeSnapshotClass for the driver with `deletionPolicy: Delete`. Without them, only NFS, hostPath and local volumes are backed up with their data. |
| vSphere CSI driver | Version 3.5 or later. vSphere allows 3 snapshots per volume by default; backdafuckup keeps a snapshot only while it reads the volume. |
| Container registry | For the mover image: the backup server pushes to it, the nodes pull from it. See [Set up the mover image](#set-up-the-mover-image). |
| Server address | Set under **Backup Infrastructure → Guest Agents**, section **Settings**, field **Address under which the guests reach this server**. Mover pods connect to this address. |
| Network | The cluster's pods reach the backup server on TCP 9555. For a direct connection, the backup server also reaches the cluster's API server. |

backdafuckup is built for RKE2 with the vSphere CSI driver. Any CSI driver with volume snapshots works the same way.

## Set up the mover image

Volume data moves through mover pods: small Linux containers that backdafuckup starts next to each volume during a
backup or a restore. The server ships the image and pushes it to your registry; the pods pull it by its digest, so the
mover always matches the server.

1. Open **Sources → Kubernetes Clusters** and select **Mover image**.
2. **Registry:** the host name and port of the registry's API, without `https://`, for example
   `registry.example.com:8443`. For Nexus, use the Docker connector of a hosted repository.
3. **Repository:** the path of the image in the registry.
4. **Push user** and **Password:** an account that may push to the repository.
5. Leave **User-Agent** empty unless a proxy in front of the registry needs something else. The default looks like the
   Docker client, because such proxies often let only Docker clients through.
6. Under **Pull secret**, choose how the nodes log in to pull the image:
   - **backdafuckup creates it (backdafuckup-registry)**: from a read-only **Pull user** and
     **Pull password**, or else from the push user;
   - **An existing secret**: a docker-registry Secret in `backdafuckup-system` that you name under **Secret name**, for
     example one that a reflector copies there;
   - **None (anonymous pulls, or the nodes have credentials)**.
7. Select **Save and push**.

The panel shows **in the registry** when the registry has the image this server ships. After a server update, the next
backup with volume data pushes the new image itself before it takes the first snapshot. A registry that cannot be reached
therefore stops a run before anything is created in the cluster.

The mover pods check the backup server's certificate like the guest agents do. If the server uses a certificate from
your own CA, set the server's certificate pins for agents (see the [configuration reference](configuration.md)), because
the image contains no internal CAs.

## Connect a cluster

backdafuckup reaches a cluster's API with a ServiceAccount token from a setup manifest that you apply yourself. It
connects in one of two ways:

- directly, when the backup server reaches the cluster's API server;
- through an agent in the cluster, which dials out to the backup server. Use it when a firewall or NAT is in between.

The setup manifest creates the work namespace `backdafuckup-system` (Pod Security level "baseline"), the ServiceAccount
`backdafuckup` with its token, and the roles. Two switches above the manifest change what it contains:

- **With the restore role** lets backdafuckup create and change objects in any namespace. Restores need it. Turn it off
  for an account that only backs up.
- **With the node agent** adds the [node agent](#install-the-node-agent).

Which permissions each role grants is listed in [Accounts and permissions](permissions.md).

### Connect a cluster directly

1. Open **Sources → Kubernetes Clusters** and select **Setup manifest**.
2. Set the switches **With the restore role** and **With the node agent** as you need them.
3. Select **Copy** or **Download**. The file is called `backdafuckup-setup.yaml`.
4. Apply it in the cluster, or deploy it through a GitOps tool such as Fleet or Argo CD:

   ```sh
   kubectl apply -f backdafuckup-setup.yaml
   ```

5. Read the token and the cluster CA from the token secret:

   ```sh
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.token}' | base64 -d
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.ca\.crt}' | base64 -d
   ```

6. Select **Add cluster** and choose **Directly: this server reaches the cluster's API server**.
7. **API server:** as in the kubeconfig's server URL, without `https://` and port, for example
   `k8s-api.example.com`. Enter the **Port** (6443 by default) and a **Display name**.
8. Paste the **ServiceAccount token** and the **Cluster CA certificate**.
9. Select **Connect and add**.

backdafuckup trusts every API server whose certificate that CA signed for the address. This also covers several API
servers behind a load balancer and renewed certificates. The token is stored encrypted.

### Connect a cluster through an agent

The agent is the mover image running as a Deployment `backdafuckup-agent` in `backdafuckup-system`. It keeps a
connection to the backup server open, and the server reaches the API server through it. The agent sends the
ServiceAccount's token and the cluster CA itself; no port has to be open towards the cluster.

1. Set the server address and the mover image first (see [Before you start](#before-you-start) and
   [Set up the mover image](#set-up-the-mover-image)).
2. Open **Sources → Kubernetes Clusters**, select **Add cluster** and choose **Through an agent in the cluster**.
3. Enter a **Display name**, for example the cluster's name in your management tool.
4. Select **Add and show the manifest**. The console pushes the mover image first if needed.
5. Select **Copy** or **Download** and apply the manifest in the cluster.
6. Wait. The console shows **Waiting for the agent to connect…** and closes the dialog once the agent is there and the
   cluster's inventory is read.

> [!WARNING]
> This manifest holds the agent's connect token. Keep it like a password.

The cluster list shows whether the agent is online, with its pod and node, or offline, with its last contact. While
the agent is offline, backups and restores of the cluster fail.

The server keeps the agent at its own version. After a server update the agent reconnects, and the server updates its
image when no session of the cluster runs.

### Change a cluster to agent access

You can move a directly connected cluster behind an agent. Its jobs and restore points stay.

1. Open **Sources → Kubernetes Clusters** and select the cluster in the list.
2. Select **Reach it through an agent**, then **Change**. The stored ServiceAccount token is removed.
3. The console shows the setup manifest with the agent. Apply it in the cluster.

Later, **Setup manifest with the agent** shows that manifest again, for example to apply it once more. To go back,
see [Change the token or go back to direct access](#change-the-token-or-go-back-to-direct-access).

### Change the token or go back to direct access

When the ServiceAccount token of a directly connected cluster changes:

1. Open **Sources → Kubernetes Clusters** and select the cluster in the list.
2. Select **Change token**, paste the new **ServiceAccount token** and, if the cluster's CA changed too, its **CA
   certificate (PEM)**. Then select **Sign in and save**.

A cluster reached through its agent goes back to direct access the same way: select **Use direct access**, enter the
**API server** and **Port**, the token and the CA certificate, and select **Sign in and save**. The server signs in
first and keeps the settings only when they reach the same cluster. Jobs and restore points stay. Afterwards remove the
agent's Deployment from the namespace `backdafuckup-system`.

## Check what a cluster offers

Open **Sources → Kubernetes Clusters**. The list shows each cluster with its **Connection**, its **Platform**, the
**Storage for volumes** (each CSI driver and how its volumes are backed up) and the number of **Namespaces** and
**Volumes**. Select a cluster to see its details in tabs:

![A cluster under Kubernetes Clusters: its volume claims with size, storage class, the workload that uses them and how their data is backed up](images/kubernetes-cluster.png)

- **Volumes:** every PVC with its size, storage class and the pods that use it. **Backup of its data** shows
  **snapshot**, **files** or **objects only**; for the last two it also names the reason.
- **Namespaces:** the PVCs of each namespace, how many of them are backed up with data, and how much data lies outside
  PVCs.
- **Pod volumes:** volumes of running pods that are not PVCs, and what containers write into their own file systems.
- **Usage numbers:** where sizes come from, see [Usage numbers](#usage-numbers).
- **Platform:** the platforms backdafuckup recognized, see [Platforms](#platforms).

**Rescan** reads the cluster again; you need the Operator role. **Remove** (Administrator role) removes the cluster from
the console. Its restore points stay, and nothing in the cluster changes.

## Volumes without snapshots

Volumes that no CSI snapshot can reach are read file by file. Each file's content is stored in chunks, deduplicated like
disk data.

- NFS, hostPath and local volumes are read through a read-only copy of their PersistentVolume. This needs no extra
  rights in the cluster. A hostPath volume that is not tied to a node is read on the node of the pod that uses it; with
  no such pod it stays objects only.
- CSI volumes without a snapshot class are read by the [node agent](#install-the-node-agent) where the kubelet has
  mounted them for a running pod. A volume that no running pod has mounted stays objects only. Block-mode PVCs cannot be
  read this way.

What is kept: files, folders, symbolic links, hard links, FIFOs and device files, owners, modes, modification and change
times, and sparse regions. Extended attributes and ACLs are not kept.

Later runs compare each volume with the job's newest restore point. A file whose size, times and inode are unchanged
is not read again. The job's fast-forward button (**Run an active full**) reads every file.

Files that change while they are read are flagged in the restore point's consistency and read again by the next run.
These volumes are read while in use, not at one moment. If their files must be consistent with each other, let the
application hold still with [hooks](#make-volumes-application-consistent-with-hooks).

NFS exports that map root to nobody (`root_squash`): backdafuckup reads such files as their owner. A file that not
even its owner may read is named in the log as a warning, with its path.

## Install the node agent

The node agent is optional. Install it to back up:
- pod volumes that you ask for (emptyDirs, on disk or in memory, and inline CSI volumes);
- CSI volumes without a snapshot class while a running pod has them mounted;
- the kubelets' usage numbers of every node.

It needs the mover image in the registry and the server address, like the mover pods.

1. Open **Sources → Kubernetes Clusters** and select **Setup manifest** (for a cluster behind an agent, select the
   cluster and then **Setup manifest with the agent**).
2. Turn on **With the node agent**.
3. Copy or download the manifest and apply it in the cluster.

The manifest adds a namespace `backdafuckup-node`, which allows privileged pods, and a DaemonSet with one pod on every
node, control-plane and tainted nodes included. The agent mounts the kubelet's directory read-only and no other host
path. It runs as root with only one capability (reading every file), a read-only root file system and no host network.
Its ServiceAccount may only read the kubelets' statistics.

The server keeps the node agent at its own version: it updates the DaemonSet at **Rescan**, and for a cluster behind an
agent when that agent connects, but never while a session of the cluster runs.

To remove the node agent, apply the setup manifest without the switch and delete what it created:

```sh
kubectl delete namespace backdafuckup-node
kubectl delete clusterrole,clusterrolebinding backdafuckup-node
```

## Pod volumes and container file systems

Data that is not in a PVC is not backed up unless you ask for it: an emptyDir, an inline CSI volume, or what a container
writes into its own file system. backdafuckup names such data in the log, with its size when the cluster has
[usage numbers](#usage-numbers).

Ask for pod volumes in one of two ways:

| Where | Effect |
|---|---|
| Pod annotation `backup.velero.io/backup-volumes` | The pod's volumes to back up, comma-separated, for example `cache,uploads`. |
| Job switch **Back up every pod volume that is not a PVC** | Every pod volume of the job's namespaces, except those named in the pod annotation `backup.velero.io/backup-volumes-excludes`. |

These are Velero's annotations, so existing annotations keep working.

- Reading pod volumes needs the node agent. Without it, or without an agent pod on the volume's node, the volumes you
  asked for are a warning and the run ends with **Warning**.
- Never read: hostPath volumes, a pod's own NFS mounts (give them a PV and a PVC instead), ConfigMaps, Secrets,
  projected and downward API volumes, and what a platform puts into pods (for example Istio's sidecar volumes).
- Container file systems are never backed up. The log names the containers that wrote most.

The tab **Pod volumes** of a cluster shows each workload's volumes with kind, size and whether they are backed up:
**asked for · node agent**, **asked for · not backed up**, **not asked for** or **never backed up**. Turn on
**Platforms' volumes too** to see the volumes of platforms as well.

Pod volumes come back as files; see [Restore Kubernetes namespaces](kubernetes-restore.md).

## Usage numbers

Usage numbers give the inventory and the backup log the sizes of pod volumes, of containers' writable layers and of PVCs,
and the containers' write rates. They come from two sources; where both have a number, the node agent's counts:

- The node agent reads the kubelets' statistics of every node. Nothing to set up.
- A Prometheus that has the cluster's storage metrics. This server queries it at each scan and backup, so it must
  reach its address.

To add a Prometheus:

1. Open **Sources → Kubernetes Clusters**, select the cluster and open the tab **Usage numbers**.
2. Select **Add Prometheus**.
3. **Prometheus URL:** the address of its API without `/api/v1`, for example `https://prometheus.example.com:9090`.
   Thanos, Mimir and VictoriaMetrics answer the same queries.
4. For basic authentication, enter **User** and the password under **Password or token**. For a
   bearer token, leave the user empty and enter the token.
5. **Label filter:** for a Prometheus of several clusters, the label matchers that every query gets, for
   example `cluster="prod"`.
6. **CA certificate:** a CA to trust instead of the system's CAs.
7. Select **Test**. It names how many series each query found, or what failed. If the server's certificate is not
   trusted, check it and select **Trust this certificate** to pin it.
8. Select **Save**. The cluster is scanned again and shows the sizes.

The default queries use these metrics; change them under **Queries** if your metrics are named differently:

| Numbers | Default metric |
|---|---|
| Pod volumes | `ephemeral_storage_container_volume_usage` (ephemeral-storage-exporter) |
| Containers' file systems | `ephemeral_storage_container_rootfs_used_bytes` (ephemeral-storage-exporter) |
| PVCs | `kubelet_volume_stats_used_bytes` (kubelet) |
| Write rates | `rate(container_fs_writes_bytes_total[1h])` (cAdvisor) |

In a query, `$namespace` stands for the namespace and `$filter` for the label filter.

NFS and hostPath PVCs get no size from the kubelet: it measures the file system the volume is on, which for an NFS export
is the whole export.

## Platforms

Kubernetes distributions, cluster managers and add-ons make objects of their own: namespaces such as `kube-system` or
`cattle-system`, roles, webhooks and the CRDs they install. backdafuckup recognizes a cluster's platforms at every scan
and at the start of every backup. They decide:
- which namespaces a whole-cluster job leaves out;
- which cluster-scoped objects are left out;
- what a restore leaves out because the platform makes it again, above all in another cluster;
- which labels and annotations mean nothing in another cluster.

The tab **Platform** of a cluster lists the platforms, what gave each away, and the namespaces they leave out. Platforms
marked **untested** have rules that come only from their public documentation.

If backdafuckup does not recognize a platform, or gets it wrong, set it by hand. You need the Administrator role.

1. Open the tab **Platform** of the cluster and select **Set platforms…**.
2. Turn on **Set by hand instead of detecting them**.
3. Select the platforms the cluster has.
4. Select **Save**.

To detect them again, turn the switch off and save.

Namespaces that whole-cluster jobs leave out with each platform:

| Platform | Kind | Namespaces left out |
|---|---|---|
| Kubernetes | base | `kube-system`, `kube-public`, `kube-node-lease` |
| RKE2, k3s, MicroK8s, k0s | distribution | none of their own |
| kind | distribution | `local-path-storage` |
| OpenShift | distribution | `openshift`, `openshift-*` |
| GKE | distribution | `gke-managed-*`, `gke-system`, `gmp-system`, `gmp-public` |
| EKS | distribution | `amazon-cloudwatch`, `amazon-guardduty` |
| AKS | distribution | `gatekeeper-system`, `app-routing-system` |
| Tanzu Kubernetes Grid | distribution | `tkg-system`, `vmware-system-*` |
| Rancher | manager | `cattle-*`, `local` |
| Fleet | manager | `fleet-*`, `cluster-fleet-*`, `cattle-fleet-*` |
| Calico / Canal | add-on | `calico-system`, `calico-apiserver`, `tigera-operator` |
| Cilium | add-on | `cilium-secrets` |
| vSphere CSI | add-on | `vmware-system-csi` |
| Longhorn | add-on | `longhorn-system` |
| Istio, Antrea | add-on | none |

> [!NOTE]
> On OpenShift, mover pods run as root. Give the `backdafuckup` ServiceAccount a security context constraint that allows
> it, for example `anyuid`. The setup manifest does not create it.

## Create a backup job for namespaces

You need the Administrator role.

1. Open **Backup Jobs** and select **New job**.
2. **Name:** give the job a name and choose **Kubernetes namespaces**.
3. **Namespaces:** choose the **Cluster**. Then do one of these:
   - select the namespaces in the list;
   - enter a label selector under **And every namespace with these labels**, see
     [Choose namespaces by their labels](#choose-namespaces-by-their-labels);
   - turn on **Back up the whole cluster**, see [Back up the whole cluster](#back-up-the-whole-cluster).
4. If you want pod volumes, turn on **Back up every pod volume that is not a PVC** (see
   [Pod volumes and container file systems](#pod-volumes-and-container-file-systems)).
5. **Storage and processing:** choose the **Backup repository** and the **Restore points to keep**. Under
   **Transport and performance** you can set **Namespaces in parallel**, **Volumes per namespace in parallel** and
   **Retries for failed namespaces**. Each volume is read by its own mover pod.
6. **Schedule** and **Summary** work as for VMs, see [Create a backup job](backup-jobs.md#create-a-backup-job).
7. Select **Create job**.

Guest processing does not apply to namespaces. For application-consistent volumes, use
[hooks](#make-volumes-application-consistent-with-hooks).

### Choose namespaces by their labels

**And every namespace with these labels** takes a label selector as `kubectl -l` does:

| Requirement | Meaning |
|---|---|
| `key=value`, `key!=value` | The label has, or has not, this value. |
| `key in (a,b)`, `key notin (a,b)` | The label's value is, or is not, one of these. |
| `key`, `!key` | The label exists, or does not exist. |

Separate requirements with commas; all of them have to hold, for example `backup=daily,tier!=test`.

- Each run asks the cluster which namespaces have the labels at that moment. A namespace that gets the labels later is
  backed up from its next run on.
- The editor shows which namespaces have the labels now (**Has the labels now**), and marks them **by labels** in the
  list. The session log names the namespaces the selector matched.
- A selector that matches no namespace gives a warning. A run with nothing left to back up ends with **Warning**.
- **Backups & Restore** lists the namespaces with their restore points, not the selector.

### Back up the whole cluster

Turn on **Back up the whole cluster** in the step **Namespaces**. Each run then backs up every namespace that exists at
that time, except those you leave out:

- **Leave out what the cluster's platforms make** (on by default): the namespaces of the platforms recognized at that run
  (see [Platforms](#platforms)). A new platform reaches the job by itself.
- **Also leave out** (or **Leave out these namespaces** when the switch above is off): names or patterns with `*`,
  separated by commas.
- `backdafuckup-system` is always left out.

Below the field, **Backed up now** shows which namespaces a run would back up today.

A job saved before platforms were recognized keeps its fixed list of left-out namespaces. Select
**Use the platform's list** to change it.

Each run also makes a restore point "Cluster-scoped objects". It holds the CRDs and their cluster-scoped objects (for
example cert-manager's ClusterIssuers), the ClusterRoles and ClusterRoleBindings that people made, and the
StorageClasses, VolumeSnapshotClasses, IngressClasses, PriorityClasses and RuntimeClasses. Webhook configurations are
kept for the record. What the platforms make, nodes and backdafuckup's own objects are left out. From such a run you can
restore the whole cluster, see [Restore Kubernetes namespaces](kubernetes-restore.md).

## Make volumes application-consistent with hooks

Each volume is [crash-consistent](glossary.md#crash-consistent) at the moment of its snapshot. To make an application
write everything to disk first, give its pod [backup hooks](glossary.md#backup-hooks). backdafuckup uses Velero's
annotations on the pod, so existing annotations keep working:

| Annotation | Meaning |
|---|---|
| `pre.hook.backup.velero.io/command` | The command as a JSON array, for example `["redis-cli", "save"]`. It runs in the pod before the first snapshot. |
| `pre.hook.backup.velero.io/container` | The container to run it in. Default: the pod's first container. |
| `pre.hook.backup.velero.io/on-error` | `Fail` (default): the namespace is not backed up. `Continue`: the backup goes on, crash-consistent with a warning. |
| `pre.hook.backup.velero.io/timeout` | How long the command may take. Default `30s`; `s` and `m` are understood. |
| `post.hook.backup.velero.io/command` and the others | The same, after the last snapshot, or after the volumes read file by file. Post-hooks also run when a snapshot or a read fails. |

Only running pods run hooks.

- When every pre-hook succeeded, the restore point shows **app-consistent (hooks)**.
- A failed hook with `on-error: Continue` makes it crash-consistent with a warning.
- The volumes of a namespace are captured one after another, because vSphere has no group snapshots.

## What happens during a backup

For each namespace, a run:
1. reads the namespace's objects;
2. runs the pre-hooks;
3. takes one snapshot per PVC that has a snapshot class, one after another;
4. reads the data of each snapshot through a mover pod, then deletes the pod, its work volume and the snapshot;
5. reads the volumes without snapshots file by file and the pod volumes you asked for;
6. runs the post-hooks.

What to expect:
- Volumes with snapshots are read in full at every run. Kubernetes CSI drivers have no changed block tracking. The
  repository still stores only the chunks that changed.
- The copy takes time. On vSphere the volume that a mover pod reads is a full copy of the snapshot on the same
  datastore, made before the mover starts.
- PVCs whose data cannot be read (a CSI volume without a snapshot class and no node agent, a block-mode PVC without
  snapshots, a hostPath volume that no pod uses) are backed up as objects only. The restore point and the log say why.

The session shows each namespace as an object and each volume as a disk; see [History and sessions](history.md).

## Leftovers in the cluster

Everything backdafuckup creates in a cluster carries the label `app.kubernetes.io/managed-by: backdafuckup`: snapshots,
work PVCs, pods and Secrets. It removes them when the session ends, also after a failure. What a crash of the server
leaves behind is removed when the server starts again, and retried every 10 minutes.

To check a cluster:

```sh
kubectl get volumesnapshot,volumesnapshotcontent -A -l app.kubernetes.io/managed-by=backdafuckup
kubectl -n backdafuckup-system get pvc,pods,secrets
```

Between sessions only the token secret `backdafuckup-token` and, if backdafuckup creates it, the pull secret
`backdafuckup-registry` stay in `backdafuckup-system`.

> [!WARNING]
> Do not delete backdafuckup's objects by hand while a session of the cluster runs.

## Limits

- Volumes go into another cluster's StorageClass without snapshots only as files: from ext or XFS, or from a volume
  backed up file by file. Any other file system needs a target class with snapshots.
- Webhook configurations and APIServices are never restored; the operators that own them make them again.
- A job chooses namespaces by name, by one label selector, or as the whole cluster with patterns to leave out.
- There is no changed block tracking and there are no group snapshots on vSphere CSI.
- File by file: no extended attributes or ACLs. Restores write hard links as copies and sparse files in full.
- Not read: a pod's hostPath volumes, block-mode PVCs without snapshots, CSI volumes without snapshots that no running
  pod has mounted, and what containers write into their own file systems.
- GitOps tools such as Fleet or Argo CD may set restored objects back to the state in Git. Restore those objects from Git,
  and use backdafuckup for the data and for objects made by hand.

## When something goes wrong

- The log of the session names the namespace, the PVC and the reason. Open it from **History**.
- Messages, their causes and what to do are listed in [Troubleshooting](troubleshooting.md).
- A message that says the ServiceAccount lacks a permission usually means the cluster has an older setup manifest, or
  one without the restore role. Apply the current manifest from **Setup manifest**.
