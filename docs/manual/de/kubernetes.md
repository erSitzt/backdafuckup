---
audience: [administrator, operator]
group: back-up
order: 14
translated-from: 5b63ed7d44c5
---
# Kubernetes-Cluster

backdafuckup sichert Namespaces von Kubernetes-Clustern: ihre Objekte und die Daten ihrer Volumes, oder einen ganzen
Cluster auf einmal. Dieses Kapitel ist für Administratoren, die Cluster verbinden und Jobs anlegen, und für Operatoren,
die sie starten und verfolgen. Wie Sie wiederherstellen, steht in
[Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md).

Sie brauchen:
- die Rolle Administrator, um einen Cluster zu verbinden, das Mover-Image einzurichten und Jobs anzulegen; die Rolle
  Operator, um einen Cluster neu zu scannen und Jobs zu starten;
- `kubectl`-Zugriff auf den Cluster mit dem Recht, Namespaces, Rollen und Bindings anzulegen;
- eine Container-Registry, in die der Backup-Server pushen und aus der die Nodes des Clusters pullen können;
- ein [Repository](glossary.md#repository) für die Backups.

## Was gesichert wird {#what-is-backed-up}

Jeder Lauf eines Jobs macht einen [Restore-Point](glossary.md#restore-point) pro Namespace. Er enthält:

- Jedes Objekt des Namespaces, Secrets eingeschlossen, und jede Custom Resource. backdafuckup behält außerdem den
  Namespace selbst, die PersistentVolumes und StorageClasses seiner [PVCs](glossary.md#pvc) und die
  CustomResourceDefinitions, die Objekte darin haben. Events, Endpoints und Leases werden ausgelassen, weil der Cluster
  sie neu erzeugt.
- Die Daten seiner PVCs, auf eine von drei Arten. Die Konsole zeigt, welche für jeden PVC gilt (siehe
  [Prüfen, was ein Cluster bietet](#check-what-a-cluster-offers)):

  | Angezeigt als | Wann | Wie die Daten gelesen werden |
  |---|---|---|
  | **snapshot** | Der CSI-Treiber des Volumes hat eine [VolumeSnapshotClass](glossary.md#volumesnapshotclass). | Aus einem CSI-Snapshot, von einem [Mover-Pod](glossary.md#mover-pod). |
  | **files** | NFS-, hostPath- und lokale Volumes; CSI-Volumes ohne Snapshot-Klasse, wenn der [Node-Agent](glossary.md#node-agent) läuft. | Datei für Datei, während das Volume in Gebrauch ist (siehe [Volumes ohne Snapshots](#volumes-without-snapshots)). |
  | **objects only** | Nichts davon. | Gar nicht: Der PVC kommt leer zurück. Die Konsole nennt den Grund. |

- Pod-Volumes, die keine PVCs sind (zum Beispiel emptyDirs), nur wenn Sie sie anfordern, siehe
  [Pod-Volumes und Container-Dateisysteme](#pod-volumes-and-container-file-systems).

Ein Job kann auch einen ganzen Cluster sichern. Er fügt dann pro Lauf einen Restore-Point "Cluster-scoped objects" hinzu,
siehe [Den ganzen Cluster sichern](#back-up-the-whole-cluster).

> [!IMPORTANT]
> Ein Restore-Point enthält die Secrets des Namespaces mit ihren Werten. Schützen Sie das Repository so, wie Sie die
> eigenen Secrets des Clusters schützen. Die Konsole zeigt nur die Schlüssel eines Secrets, nie seine Werte.

## Bevor Sie beginnen {#before-you-start}

| Was | Benötigt |
|---|---|
| Volume-Snapshots | Die Snapshot-CRDs und der Snapshot-Controller (RKE2 bringt beides mit), der Snapshotter des CSI-Treibers und eine VolumeSnapshotClass für den Treiber mit `deletionPolicy: Delete`. Ohne sie werden nur NFS-, hostPath- und lokale Volumes mit ihren Daten gesichert. |
| vSphere-CSI-Treiber | Version 3.5 oder neuer. vSphere erlaubt standardmäßig 3 Snapshots pro Volume; backdafuckup behält einen Snapshot nur, solange es das Volume liest. |
| Container-Registry | Für das Mover-Image: Der Backup-Server pusht hinein, die Nodes pullen daraus. Siehe [Das Mover-Image einrichten](#set-up-the-mover-image). |
| Server-Adresse | Eingestellt unter **Backup Infrastructure → Guest Agents**, Abschnitt **Settings**, Feld **Address under which the guests reach this server**. Mover-Pods verbinden sich mit dieser Adresse. |
| Netzwerk | Die Pods des Clusters erreichen den Backup-Server auf TCP 9555. Für eine direkte Verbindung erreicht der Backup-Server außerdem den API-Server des Clusters. |

backdafuckup ist für RKE2 mit dem vSphere-CSI-Treiber gebaut. Jeder CSI-Treiber mit Volume-Snapshots funktioniert
genauso.

## Das Mover-Image einrichten {#set-up-the-mover-image}

Volume-Daten bewegen sich über Mover-Pods: kleine Linux-Container, die backdafuckup während eines Backups oder Restores
neben jedem Volume startet. Der Server bringt das Image mit und pusht es in Ihre Registry; die Pods pullen es über
seinen Digest, der Mover passt also immer zum Server.

1. Öffnen Sie **Sources → Kubernetes Clusters** und wählen Sie **Mover image**.
2. **Registry:** Hostname und Port der API der Registry, ohne `https://`, zum Beispiel `registry.example.com:8443`. Für
   Nexus verwenden Sie den Docker-Connector eines Hosted Repository.
3. **Repository:** der Pfad des Images in der Registry.
4. **Push user** und **Password:** ein Konto, das in das Repository pushen darf.
5. Lassen Sie **User-Agent** leer, es sei denn, ein Proxy vor der Registry braucht etwas anderes. Die Voreinstellung
   sieht aus wie der Docker-Client, weil solche Proxys oft nur Docker-Clients durchlassen.
6. Wählen Sie unter **Pull secret**, wie sich die Nodes zum Pullen des Images anmelden:
   - **backdafuckup creates it (backdafuckup-registry)**: aus einem **Pull user** mit reinem Lesezugriff und
     **Pull password**, sonst aus dem Push-Benutzer;
   - **An existing secret**: ein docker-registry-Secret in `backdafuckup-system`, das Sie unter **Secret name** nennen,
     zum Beispiel eines, das ein Reflector dorthin kopiert;
   - **None (anonymous pulls, or the nodes have credentials)**.
7. Wählen Sie **Save and push**.

Das Panel zeigt **in the registry**, wenn die Registry das Image hat, das dieser Server mitbringt. Nach einem
Server-Update pusht das nächste Backup mit Volume-Daten das neue Image selbst, bevor es den ersten Snapshot macht. Eine
Registry, die nicht erreichbar ist, hält einen Lauf daher an, bevor im Cluster etwas angelegt wird.

Die Mover-Pods prüfen das Zertifikat des Backup-Servers wie die Gast-Agenten. Verwendet der Server ein Zertifikat Ihrer
eigenen CA, legen Sie die Zertifikats-Pins des Servers für Agenten fest (siehe die
[Konfigurationsreferenz](configuration.md)), weil das Image keine internen CAs enthält.

## Einen Cluster verbinden {#connect-a-cluster}

backdafuckup erreicht die API eines Clusters mit einem ServiceAccount-Token aus einem Setup-Manifest, das Sie selbst
anwenden. Es verbindet sich auf eine von zwei Arten:

- direkt, wenn der Backup-Server den API-Server des Clusters erreicht;
- über einen Agenten im Cluster, der sich nach außen zum Backup-Server verbindet. Verwenden Sie das, wenn eine Firewall
  oder NAT dazwischen liegt.

Das Setup-Manifest legt den Arbeits-Namespace `backdafuckup-system` (Pod-Security-Stufe "baseline"), den
ServiceAccount `backdafuckup` mit seinem Token und die Rollen an. Zwei Schalter über dem Manifest ändern, was es enthält:

- **With the restore role** erlaubt backdafuckup, Objekte in jedem Namespace anzulegen und zu ändern. Restores brauchen
  das. Schalten Sie es für ein Konto aus, das nur sichert.
- **With the node agent** fügt den [Node-Agenten](#install-the-node-agent) hinzu.

Welche Berechtigungen jede Rolle gewährt, steht in [Konten und Berechtigungen](permissions.md).

### Einen Cluster direkt verbinden {#connect-a-cluster-directly}

1. Öffnen Sie **Sources → Kubernetes Clusters** und wählen Sie **Setup manifest**.
2. Stellen Sie die Schalter **With the restore role** und **With the node agent** so ein, wie Sie sie brauchen.
3. Wählen Sie **Copy** oder **Download**. Die Datei heißt `backdafuckup-setup.yaml`.
4. Wenden Sie sie im Cluster an oder verteilen Sie sie über ein GitOps-Werkzeug wie Fleet oder Argo CD:

   ```sh
   kubectl apply -f backdafuckup-setup.yaml
   ```

5. Lesen Sie das Token und die Cluster-CA aus dem Token-Secret:

   ```sh
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.token}' | base64 -d
   kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.ca\.crt}' | base64 -d
   ```

6. Wählen Sie **Add cluster** und dann **Directly: this server reaches the cluster's API server**.
7. **API server:** wie in der Server-URL der kubeconfig, ohne `https://` und Port, zum Beispiel `k8s-api.example.com`.
   Geben Sie den **Port** (Voreinstellung 6443) und einen **Display name** ein.
8. Fügen Sie das **ServiceAccount token** und das **Cluster CA certificate** ein.
9. Wählen Sie **Connect and add**.

backdafuckup vertraut jedem API-Server, dessen Zertifikat diese CA für die Adresse signiert hat. Das deckt auch mehrere
API-Server hinter einem Load Balancer und erneuerte Zertifikate ab. Das Token wird verschlüsselt gespeichert.

### Einen Cluster über einen Agenten verbinden {#connect-a-cluster-through-an-agent}

Der Agent ist das Mover-Image, das als Deployment `backdafuckup-agent` in `backdafuckup-system` läuft. Er hält eine
Verbindung zum Backup-Server offen, und der Server erreicht den API-Server über sie. Der Agent sendet das Token des
ServiceAccounts und die Cluster-CA selbst; zum Cluster hin muss kein Port offen sein.

1. Legen Sie zuerst die Server-Adresse und das Mover-Image fest (siehe [Bevor Sie beginnen](#before-you-start) und
   [Das Mover-Image einrichten](#set-up-the-mover-image)).
2. Öffnen Sie **Sources → Kubernetes Clusters**, wählen Sie **Add cluster** und dann
   **Through an agent in the cluster**.
3. Geben Sie einen **Display name** ein, zum Beispiel den Namen des Clusters in Ihrem Management-Werkzeug.
4. Wählen Sie **Add and show the manifest**. Die Konsole pusht bei Bedarf zuerst das Mover-Image.
5. Wählen Sie **Copy** oder **Download** und wenden Sie das Manifest im Cluster an.
6. Warten Sie. Die Konsole zeigt **Waiting for the agent to connect…** und schließt den Dialog, sobald der Agent da ist
   und das Inventar des Clusters gelesen ist.

> [!WARNING]
> Dieses Manifest enthält das Verbindungs-Token des Agenten. Verwahren Sie es wie ein Passwort.

Die Cluster-Liste zeigt, ob der Agent online ist, mit seinem Pod und Node, oder offline, mit seinem letzten Kontakt.
Solange der Agent offline ist, schlagen Backups und Restores des Clusters fehl.

Der Server hält den Agenten auf seiner eigenen Version. Nach einem Server-Update verbindet sich der Agent neu, und der
Server aktualisiert sein Image, wenn keine Session des Clusters läuft.

### Einen Cluster auf Agent-Zugriff umstellen {#change-a-cluster-to-agent-access}

Sie können einen direkt verbundenen Cluster hinter einen Agenten verlegen. Seine Jobs und Restore-Points bleiben.

1. Öffnen Sie **Sources → Kubernetes Clusters** und wählen Sie den Cluster in der Liste.
2. Wählen Sie **Reach it through an agent** und dann **Change**. Das gespeicherte ServiceAccount-Token wird entfernt.
3. Die Konsole zeigt das Setup-Manifest mit dem Agenten. Wenden Sie es im Cluster an.

Später zeigt **Setup manifest with the agent** dieses Manifest wieder, zum Beispiel um es noch einmal anzuwenden. Zum
Zurückwechseln siehe
[Das Token ändern oder zum direkten Zugriff zurückkehren](#change-the-token-or-go-back-to-direct-access).

### Das Token ändern oder zum direkten Zugriff zurückkehren {#change-the-token-or-go-back-to-direct-access}

Wenn sich das ServiceAccount-Token eines direkt verbundenen Clusters ändert:

1. Öffnen Sie **Sources → Kubernetes Clusters** und wählen Sie den Cluster in der Liste.
2. Wählen Sie **Change token**, fügen Sie das neue **ServiceAccount token** ein und, falls sich auch die CA des Clusters
   geändert hat, ihr **CA certificate (PEM)**. Wählen Sie dann **Sign in and save**.

Ein Cluster, der über seinen Agenten erreicht wird, kehrt auf dieselbe Weise zum direkten Zugriff zurück: Wählen Sie
**Use direct access**, geben Sie **API server** und **Port**, das Token und das CA-Zertifikat ein und wählen Sie
**Sign in and save**. Der Server meldet sich zuerst an und behält die Einstellungen nur, wenn sie denselben Cluster
erreichen. Jobs und Restore-Points bleiben. Entfernen Sie danach das Deployment des Agenten aus dem Namespace
`backdafuckup-system`.

## Prüfen, was ein Cluster bietet {#check-what-a-cluster-offers}

Öffnen Sie **Sources → Kubernetes Clusters**. Die Liste zeigt jeden Cluster mit seiner **Connection**, seiner
**Platform**, dem **Storage for volumes** (jeder CSI-Treiber und wie seine Volumes gesichert werden) und der Zahl der
**Namespaces** und **Volumes**. Wählen Sie einen Cluster, um seine Details in Reitern zu sehen:

![Ein Cluster unter Kubernetes Clusters: seine Volume Claims mit Größe, Storage-Klasse, dem Workload, der sie verwendet, und wie ihre Daten gesichert werden](images/kubernetes-cluster.png)

- **Volumes:** jeder PVC mit seiner Größe, seiner Storage-Klasse und den Pods, die ihn verwenden. **Backup of its data**
  zeigt **snapshot**, **files** oder **objects only**; bei den letzten beiden nennt es auch den Grund.
- **Namespaces:** die PVCs jedes Namespaces, wie viele davon mit Daten gesichert werden und wie viele Daten außerhalb von
  PVCs liegen.
- **Pod volumes:** Volumes laufender Pods, die keine PVCs sind, und was Container in ihre eigenen Dateisysteme schreiben.
- **Usage numbers:** woher die Größen kommen, siehe [Nutzungszahlen](#usage-numbers).
- **Platform:** die Plattformen, die backdafuckup erkannt hat, siehe [Plattformen](#platforms).

**Rescan** liest den Cluster neu; Sie brauchen die Rolle Operator. **Remove** (Rolle Administrator) entfernt den Cluster
aus der Konsole. Seine Restore-Points bleiben, und im Cluster ändert sich nichts.

## Volumes ohne Snapshots {#volumes-without-snapshots}

Volumes, die kein CSI-Snapshot erreicht, werden Datei für Datei gelesen. Der Inhalt jeder Datei wird in Chunks
gespeichert und wie Datenträger-Daten dedupliziert.

- NFS-, hostPath- und lokale Volumes werden über eine schreibgeschützte Kopie ihres PersistentVolumes gelesen. Das
  braucht keine zusätzlichen Rechte im Cluster. Ein hostPath-Volume, das nicht an einen Node gebunden ist, wird auf dem
  Node des Pods gelesen, der es verwendet; ohne einen solchen Pod bleibt es bei objects only.
- CSI-Volumes ohne Snapshot-Klasse liest der [Node-Agent](#install-the-node-agent) dort, wo das kubelet sie für einen
  laufenden Pod eingehängt hat. Ein Volume, das kein laufender Pod eingehängt hat, bleibt bei objects only. PVCs im
  Block-Modus lassen sich so nicht lesen.

Was behalten wird: Dateien, Ordner, symbolische Links, Hardlinks, FIFOs und Gerätedateien, Besitzer, Modi, Änderungs-
und Statusänderungszeiten sowie Sparse-Bereiche. Erweiterte Attribute und ACLs werden nicht behalten.

Spätere Läufe vergleichen jedes Volume mit dem neuesten Restore-Point des Jobs. Eine Datei, deren Größe, Zeiten und
Inode unverändert sind, wird nicht noch einmal gelesen. Der Vorspul-Knopf des Jobs (**Run an active full**) liest jede
Datei.

Dateien, die sich ändern, während sie gelesen werden, werden in der Konsistenz des Restore-Points markiert und vom
nächsten Lauf erneut gelesen. Diese Volumes werden gelesen, während sie in Gebrauch sind, nicht zu einem Zeitpunkt.
Müssen ihre Dateien untereinander konsistent sein, lassen Sie die Anwendung mit
[Hooks](#make-volumes-application-consistent-with-hooks) stillhalten.

NFS-Exporte, die root auf nobody abbilden (`root_squash`): backdafuckup liest solche Dateien als ihr Besitzer. Eine
Datei, die nicht einmal ihr Besitzer lesen darf, wird im Log als Warnung mit ihrem Pfad genannt.

## Den Node-Agenten installieren {#install-the-node-agent}

Der Node-Agent ist optional. Installieren Sie ihn, um Folgendes zu sichern:
- Pod-Volumes, die Sie anfordern (emptyDirs, auf Datenträger oder im Arbeitsspeicher, und Inline-CSI-Volumes);
- CSI-Volumes ohne Snapshot-Klasse, solange ein laufender Pod sie eingehängt hat;
- die Nutzungszahlen der kubelets jedes Nodes.

Er braucht das Mover-Image in der Registry und die Server-Adresse, wie die Mover-Pods.

1. Öffnen Sie **Sources → Kubernetes Clusters** und wählen Sie **Setup manifest** (bei einem Cluster hinter einem Agenten
   wählen Sie den Cluster und dann **Setup manifest with the agent**).
2. Schalten Sie **With the node agent** ein.
3. Kopieren Sie das Manifest oder laden Sie es herunter und wenden Sie es im Cluster an.

Das Manifest fügt einen Namespace `backdafuckup-node` hinzu, der privilegierte Pods erlaubt, und ein DaemonSet mit einem
Pod auf jedem Node, Control-Plane- und Nodes mit Taints eingeschlossen. Der Agent bindet das Verzeichnis des kubelets
schreibgeschützt ein und keinen anderen Host-Pfad. Er läuft als root mit nur einer Capability (jede Datei lesen), einem
schreibgeschützten Root-Dateisystem und ohne Host-Netzwerk. Sein ServiceAccount darf nur die Statistiken der kubelets
lesen.

Der Server hält den Node-Agenten auf seiner eigenen Version: Er aktualisiert das DaemonSet bei **Rescan** und, bei einem
Cluster hinter einem Agenten, wenn sich dieser Agent verbindet, aber nie, während eine Session des Clusters läuft.

Um den Node-Agenten zu entfernen, wenden Sie das Setup-Manifest ohne den Schalter an und löschen Sie, was er angelegt
hat:

```sh
kubectl delete namespace backdafuckup-node
kubectl delete clusterrole,clusterrolebinding backdafuckup-node
```

## Pod-Volumes und Container-Dateisysteme {#pod-volumes-and-container-file-systems}

Daten, die nicht in einem PVC liegen, werden nur gesichert, wenn Sie sie anfordern: ein emptyDir, ein Inline-CSI-Volume
oder was ein Container in sein eigenes Dateisystem schreibt. backdafuckup nennt solche Daten im Log, mit ihrer Größe,
wenn der Cluster [Nutzungszahlen](#usage-numbers) hat.

Fordern Sie Pod-Volumes auf eine von zwei Arten an:

| Wo | Wirkung |
|---|---|
| Pod-Annotation `backup.velero.io/backup-volumes` | Die zu sichernden Volumes des Pods, durch Kommas getrennt, zum Beispiel `cache,uploads`. |
| Job-Schalter **Back up every pod volume that is not a PVC** | Jedes Pod-Volume der Namespaces des Jobs, außer denen, die in der Pod-Annotation `backup.velero.io/backup-volumes-excludes` genannt sind. |

Das sind die Annotationen von Velero, vorhandene Annotationen funktionieren also weiter.

- Pod-Volumes zu lesen, braucht den Node-Agenten. Ohne ihn, oder ohne einen Agent-Pod auf dem Node des Volumes, sind die
  angeforderten Volumes eine Warnung, und der Lauf endet mit **Warning**.
- Nie gelesen: hostPath-Volumes, eigene NFS-Mounts eines Pods (geben Sie ihnen stattdessen ein PV und einen PVC),
  ConfigMaps, Secrets, projected- und Downward-API-Volumes und was eine Plattform in Pods einbringt (zum Beispiel die
  Sidecar-Volumes von Istio).
- Container-Dateisysteme werden nie gesichert. Das Log nennt die Container, die am meisten geschrieben haben.

Der Reiter **Pod volumes** eines Clusters zeigt die Volumes jedes Workloads mit Art, Größe und ob sie gesichert werden:
**asked for · node agent**, **asked for · not backed up**, **not asked for** oder **never backed up**. Schalten Sie
**Platforms' volumes too** ein, um auch die Volumes von Plattformen zu sehen.

Pod-Volumes kommen als Dateien zurück; siehe [Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md).

## Nutzungszahlen {#usage-numbers}

Nutzungszahlen geben dem Inventar und dem Backup-Log die Größen von Pod-Volumes, von beschreibbaren Schichten der
Container und von PVCs sowie die Schreibraten der Container. Sie kommen aus zwei Quellen; wo beide eine Zahl haben, zählt
die des Node-Agenten:

- Der Node-Agent liest die Statistiken der kubelets jedes Nodes. Nichts einzurichten.
- Ein Prometheus, der die Storage-Metriken des Clusters hat. Dieser Server fragt ihn bei jedem Scan und Backup ab, muss
  also seine Adresse erreichen.

So fügen Sie einen Prometheus hinzu:

1. Öffnen Sie **Sources → Kubernetes Clusters**, wählen Sie den Cluster und öffnen Sie den Reiter **Usage numbers**.
2. Wählen Sie **Add Prometheus**.
3. **Prometheus URL:** die Adresse seiner API ohne `/api/v1`, zum Beispiel `https://prometheus.example.com:9090`.
   Thanos, Mimir und VictoriaMetrics beantworten dieselben Abfragen.
4. Für Basic Authentication geben Sie **User** und das Passwort unter **Password or token** ein. Für ein Bearer-Token
   lassen Sie den Benutzer leer und geben das Token ein.
5. **Label filter:** für einen Prometheus mehrerer Cluster die Label-Matcher, die jede Abfrage bekommt, zum Beispiel
   `cluster="prod"`.
6. **CA certificate:** eine CA, der statt den CAs des Systems vertraut wird.
7. Wählen Sie **Test**. Der Test nennt, wie viele Serien jede Abfrage gefunden hat, oder was fehlgeschlagen ist. Wird
   dem Zertifikat des Servers nicht vertraut, prüfen Sie es und wählen Sie **Trust this certificate**, um es zu pinnen.
8. Wählen Sie **Save**. Der Cluster wird neu gescannt und zeigt die Größen.

Die voreingestellten Abfragen verwenden diese Metriken; ändern Sie sie unter **Queries**, wenn Ihre Metriken anders
heißen:

| Zahlen | Voreingestellte Metrik |
|---|---|
| Pod-Volumes | `ephemeral_storage_container_volume_usage` (ephemeral-storage-exporter) |
| Dateisysteme der Container | `ephemeral_storage_container_rootfs_used_bytes` (ephemeral-storage-exporter) |
| PVCs | `kubelet_volume_stats_used_bytes` (kubelet) |
| Schreibraten | `rate(container_fs_writes_bytes_total[1h])` (cAdvisor) |

In einer Abfrage steht `$namespace` für den Namespace und `$filter` für den Label-Filter.

NFS- und hostPath-PVCs bekommen vom kubelet keine Größe: Es misst das Dateisystem, auf dem das Volume liegt, und das ist
bei einem NFS-Export der ganze Export.

## Plattformen {#platforms}

Kubernetes-Distributionen, Cluster-Manager und Add-ons legen eigene Objekte an: Namespaces wie `kube-system` oder
`cattle-system`, Rollen, Webhooks und die CRDs, die sie installieren. backdafuckup erkennt die Plattformen eines Clusters
bei jedem Scan und zu Beginn jedes Backups. Sie entscheiden:
- welche Namespaces ein Job für den ganzen Cluster auslässt;
- welche clusterweiten Objekte ausgelassen werden;
- was ein Restore auslässt, weil die Plattform es neu erzeugt, vor allem in einem anderen Cluster;
- welche Labels und Annotationen in einem anderen Cluster nichts bedeuten.

Der Reiter **Platform** eines Clusters listet die Plattformen, woran jede erkannt wurde, und die Namespaces, die sie
auslassen. Als **untested** markierte Plattformen haben Regeln, die nur aus ihrer öffentlichen Dokumentation stammen.

Erkennt backdafuckup eine Plattform nicht oder falsch, legen Sie sie von Hand fest. Sie brauchen die Rolle
Administrator.

1. Öffnen Sie den Reiter **Platform** des Clusters und wählen Sie **Set platforms…**.
2. Schalten Sie **Set by hand instead of detecting them** ein.
3. Wählen Sie die Plattformen, die der Cluster hat.
4. Wählen Sie **Save**.

Um sie wieder erkennen zu lassen, schalten Sie den Schalter aus und speichern Sie.

Namespaces, die Jobs für den ganzen Cluster bei jeder Plattform auslassen:

| Plattform | Art | Ausgelassene Namespaces |
|---|---|---|
| Kubernetes | Basis | `kube-system`, `kube-public`, `kube-node-lease` |
| RKE2, k3s, MicroK8s, k0s | Distribution | keine eigenen |
| kind | Distribution | `local-path-storage` |
| OpenShift | Distribution | `openshift`, `openshift-*` |
| GKE | Distribution | `gke-managed-*`, `gke-system`, `gmp-system`, `gmp-public` |
| EKS | Distribution | `amazon-cloudwatch`, `amazon-guardduty` |
| AKS | Distribution | `gatekeeper-system`, `app-routing-system` |
| Tanzu Kubernetes Grid | Distribution | `tkg-system`, `vmware-system-*` |
| Rancher | Manager | `cattle-*`, `local` |
| Fleet | Manager | `fleet-*`, `cluster-fleet-*`, `cattle-fleet-*` |
| Calico / Canal | Add-on | `calico-system`, `calico-apiserver`, `tigera-operator` |
| Cilium | Add-on | `cilium-secrets` |
| vSphere CSI | Add-on | `vmware-system-csi` |
| Longhorn | Add-on | `longhorn-system` |
| Istio, Antrea | Add-on | keine |

> [!NOTE]
> Unter OpenShift laufen Mover-Pods als root. Geben Sie dem ServiceAccount `backdafuckup` eine Security Context
> Constraint, die das erlaubt, zum Beispiel `anyuid`. Das Setup-Manifest legt sie nicht an.

## Einen Backup-Job für Namespaces anlegen {#create-a-backup-job-for-namespaces}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Jobs** und wählen Sie **New job**.
2. **Name:** Geben Sie dem Job einen Namen und wählen Sie **Kubernetes namespaces**.
3. **Namespaces:** Wählen Sie den **Cluster**. Tun Sie dann eines davon:
   - Wählen Sie die Namespaces in der Liste;
   - geben Sie unter **And every namespace with these labels** einen Label-Selektor ein, siehe
     [Namespaces nach ihren Labels wählen](#choose-namespaces-by-their-labels);
   - schalten Sie **Back up the whole cluster** ein, siehe [Den ganzen Cluster sichern](#back-up-the-whole-cluster).
4. Wenn Sie Pod-Volumes wollen, schalten Sie **Back up every pod volume that is not a PVC** ein (siehe
   [Pod-Volumes und Container-Dateisysteme](#pod-volumes-and-container-file-systems)).
5. **Storage and processing:** Wählen Sie das **Backup repository** und die **Restore points to keep**. Unter
   **Transport and performance** können Sie **Namespaces in parallel**, **Volumes per namespace in parallel** und
   **Retries for failed namespaces** einstellen. Jedes Volume wird von seinem eigenen Mover-Pod gelesen.
6. **Schedule** und **Summary** funktionieren wie bei VMs, siehe
   [Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job).
7. Wählen Sie **Create job**.

Gastverarbeitung gilt nicht für Namespaces. Für anwendungskonsistente Volumes verwenden Sie
[Hooks](#make-volumes-application-consistent-with-hooks).

### Namespaces nach ihren Labels wählen {#choose-namespaces-by-their-labels}

**And every namespace with these labels** nimmt einen Label-Selektor wie `kubectl -l`:

| Bedingung | Bedeutung |
|---|---|
| `key=value`, `key!=value` | Das Label hat diesen Wert bzw. hat ihn nicht. |
| `key in (a,b)`, `key notin (a,b)` | Der Wert des Labels ist einer davon bzw. keiner davon. |
| `key`, `!key` | Das Label existiert bzw. existiert nicht. |

Trennen Sie Bedingungen mit Kommas; alle müssen zutreffen, zum Beispiel `backup=daily,tier!=test`.

- Jeder Lauf fragt den Cluster, welche Namespaces in diesem Moment die Labels haben. Ein Namespace, der die Labels
  später bekommt, wird ab seinem nächsten Lauf gesichert.
- Der Editor zeigt, welche Namespaces die Labels jetzt haben (**Has the labels now**), und markiert sie in der Liste mit
  **by labels**. Das Session-Log nennt die Namespaces, auf die der Selektor gepasst hat.
- Ein Selektor, der auf keinen Namespace passt, ergibt eine Warnung. Ein Lauf, für den nichts zu sichern bleibt, endet
  mit **Warning**.
- **Backups & Restore** listet die Namespaces mit ihren Restore-Points, nicht den Selektor.

### Den ganzen Cluster sichern {#back-up-the-whole-cluster}

Schalten Sie im Schritt **Namespaces** **Back up the whole cluster** ein. Jeder Lauf sichert dann jeden Namespace, der zu
diesem Zeitpunkt existiert, außer denen, die Sie auslassen:

- **Leave out what the cluster's platforms make** (standardmäßig an): die Namespaces der Plattformen, die bei diesem
  Lauf erkannt wurden (siehe [Plattformen](#platforms)). Eine neue Plattform erreicht den Job von selbst.
- **Also leave out** (oder **Leave out these namespaces**, wenn der Schalter darüber aus ist): Namen oder Muster mit
  `*`, durch Kommas getrennt.
- `backdafuckup-system` wird immer ausgelassen.

Unter dem Feld zeigt **Backed up now**, welche Namespaces ein Lauf heute sichern würde.

Ein Job, der gespeichert wurde, bevor Plattformen erkannt wurden, behält seine feste Liste ausgelassener Namespaces.
Wählen Sie **Use the platform's list**, um sie zu ändern.

Jeder Lauf macht außerdem einen Restore-Point "Cluster-scoped objects". Er enthält die CRDs und ihre clusterweiten
Objekte (zum Beispiel die ClusterIssuers von cert-manager), die ClusterRoles und ClusterRoleBindings, die Menschen
angelegt haben, und die StorageClasses, VolumeSnapshotClasses, IngressClasses, PriorityClasses und RuntimeClasses.
Webhook-Konfigurationen werden zur Dokumentation behalten. Was die Plattformen anlegen, Nodes und die eigenen Objekte von
backdafuckup werden ausgelassen. Aus einem solchen Lauf können Sie den ganzen Cluster wiederherstellen, siehe
[Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md).

## Volumes mit Hooks anwendungskonsistent machen {#make-volumes-application-consistent-with-hooks}

Jedes Volume ist im Moment seines Snapshots [absturzkonsistent](glossary.md#crash-consistent). Damit eine Anwendung
zuerst alles auf den Datenträger schreibt, geben Sie ihrem Pod [Backup-Hooks](glossary.md#backup-hooks). backdafuckup
verwendet die Annotationen von Velero am Pod, vorhandene Annotationen funktionieren also weiter:

| Annotation | Bedeutung |
|---|---|
| `pre.hook.backup.velero.io/command` | Der Befehl als JSON-Array, zum Beispiel `["redis-cli", "save"]`. Er läuft im Pod vor dem ersten Snapshot. |
| `pre.hook.backup.velero.io/container` | Der Container, in dem er läuft. Voreinstellung: der erste Container des Pods. |
| `pre.hook.backup.velero.io/on-error` | `Fail` (Voreinstellung): Der Namespace wird nicht gesichert. `Continue`: Das Backup geht weiter, absturzkonsistent mit einer Warnung. |
| `pre.hook.backup.velero.io/timeout` | Wie lange der Befehl dauern darf. Voreinstellung `30s`; `s` und `m` werden verstanden. |
| `post.hook.backup.velero.io/command` und die anderen | Dasselbe, nach dem letzten Snapshot oder nach den Datei für Datei gelesenen Volumes. Post-Hooks laufen auch, wenn ein Snapshot oder ein Lesevorgang fehlschlägt. |

Nur laufende Pods führen Hooks aus.

- Wenn jeder Pre-Hook erfolgreich war, zeigt der Restore-Point **app-consistent (hooks)**.
- Ein fehlgeschlagener Hook mit `on-error: Continue` macht ihn mit einer Warnung absturzkonsistent.
- Die Volumes eines Namespaces werden nacheinander erfasst, weil vSphere keine Gruppen-Snapshots hat.

## Was während eines Backups passiert {#what-happens-during-a-backup}

Für jeden Namespace führt ein Lauf diese Schritte aus:
1. die Objekte des Namespaces lesen;
2. die Pre-Hooks ausführen;
3. einen Snapshot pro PVC machen, der eine Snapshot-Klasse hat, einen nach dem anderen;
4. die Daten jedes Snapshots über einen Mover-Pod lesen, dann den Pod, sein Arbeits-Volume und den Snapshot löschen;
5. die Volumes ohne Snapshots Datei für Datei lesen und die Pod-Volumes, die Sie angefordert haben;
6. die Post-Hooks ausführen.

Was Sie erwarten können:
- Volumes mit Snapshots werden bei jedem Lauf vollständig gelesen. CSI-Treiber von Kubernetes haben keine
  Änderungsverfolgung. Das Repository speichert trotzdem nur die geänderten Chunks.
- Die Kopie braucht Zeit. Unter vSphere ist das Volume, das ein Mover-Pod liest, eine vollständige Kopie des Snapshots
  auf demselben Datastore, angelegt, bevor der Mover startet.
- PVCs, deren Daten sich nicht lesen lassen (ein CSI-Volume ohne Snapshot-Klasse und ohne Node-Agent, ein PVC im
  Block-Modus ohne Snapshots, ein hostPath-Volume, das kein Pod verwendet), werden nur als Objekte gesichert. Der
  Restore-Point und das Log sagen warum.

Die Session zeigt jeden Namespace als Objekt und jedes Volume als Datenträger; siehe
[History und Sessions](history.md).

## Überreste im Cluster {#leftovers-in-the-cluster}

Alles, was backdafuckup in einem Cluster anlegt, trägt das Label `app.kubernetes.io/managed-by: backdafuckup`:
Snapshots, Arbeits-PVCs, Pods und Secrets. Es entfernt sie, wenn die Session endet, auch nach einem Fehler. Was ein
Absturz des Servers zurücklässt, wird entfernt, wenn der Server wieder startet, und alle 10 Minuten erneut versucht.

So prüfen Sie einen Cluster:

```sh
kubectl get volumesnapshot,volumesnapshotcontent -A -l app.kubernetes.io/managed-by=backdafuckup
kubectl -n backdafuckup-system get pvc,pods,secrets
```

Zwischen Sessions bleiben nur das Token-Secret `backdafuckup-token` und, falls backdafuckup es anlegt, das Pull-Secret
`backdafuckup-registry` in `backdafuckup-system`.

> [!WARNING]
> Löschen Sie die Objekte von backdafuckup nicht von Hand, während eine Session des Clusters läuft.

## Grenzen {#limits}

- Volumes kommen in die StorageClass eines anderen Clusters ohne Snapshots nur als Dateien: von ext oder XFS oder von
  einem Volume, das Datei für Datei gesichert wurde. Jedes andere Dateisystem braucht eine Ziel-Klasse mit Snapshots.
- Webhook-Konfigurationen und APIServices werden nie wiederhergestellt; die Operatoren, denen sie gehören, legen sie neu
  an.
- Ein Job wählt Namespaces nach Namen, nach einem Label-Selektor oder als ganzen Cluster mit Mustern zum Auslassen.
- Es gibt keine Änderungsverfolgung und keine Gruppen-Snapshots unter vSphere CSI.
- Datei für Datei: keine erweiterten Attribute oder ACLs. Restores schreiben Hardlinks als Kopien und Sparse-Dateien
  vollständig.
- Nicht gelesen: hostPath-Volumes eines Pods, PVCs im Block-Modus ohne Snapshots, CSI-Volumes ohne Snapshots, die kein
  laufender Pod eingehängt hat, und was Container in ihre eigenen Dateisysteme schreiben.
- GitOps-Werkzeuge wie Fleet oder Argo CD setzen wiederhergestellte Objekte womöglich auf den Stand in Git zurück.
  Stellen Sie diese Objekte aus Git wieder her und verwenden Sie backdafuckup für die Daten und für von Hand angelegte
  Objekte.

## Wenn etwas schiefgeht {#when-something-goes-wrong}

- Das Log der Session nennt den Namespace, den PVC und den Grund. Öffnen Sie es über **History**.
- Meldungen, ihre Ursachen und was zu tun ist, stehen in [Fehlerbehebung](troubleshooting.md).
- Eine Meldung, dass dem ServiceAccount eine Berechtigung fehlt, bedeutet meist, dass der Cluster ein älteres
  Setup-Manifest hat oder eines ohne die Restore-Rolle. Wenden Sie das aktuelle Manifest aus **Setup manifest** an.
