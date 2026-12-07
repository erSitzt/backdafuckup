---
audience: [restore-operator]
group: restore
order: 70
translated-from: 365c8b28d488
---
# Kubernetes-Namespaces wiederherstellen

Aus dem [Restore-Point](glossary.md#restore-point) eines Namespaces stellen Sie den ganzen Namespace, einzelne Apps,
einzelne [PVCs](glossary.md#pvc), einzelne Objekte oder Dateien eines Volumes wieder her, in denselben Cluster oder in
einen anderen. Aus einem Lauf eines Jobs für den ganzen Cluster stellen Sie den ganzen Cluster wieder her.

Sie brauchen:
- die Rolle Restore operator für alles. Eine Rolle auf einer Objektgruppe erreicht keine Namespaces;
- ein Setup-Manifest mit der Restore-Rolle im Ziel-Cluster (**With the restore role**, siehe
  [Kubernetes-Cluster](kubernetes.md)). Ohne sie verweigert der Cluster das Anlegen von Objekten;
- für einen Restore in einen anderen Cluster: diesen Cluster, hinzugefügt unter **Sources → Kubernetes Clusters**, mit
  dem Mover-Image in einer Registry, aus der er pullen kann.

## Wählen, was wiederhergestellt wird {#choose-what-to-restore}

1. Öffnen Sie **Backups & Restore** und suchen Sie den Namespace (siehe
   [Einen Restore-Point finden](restore.md#find-a-restore-point)). Wählen Sie **Kubernetes namespaces** über der Liste,
   um nur Namespaces zu sehen.
2. Wählen Sie **Restore** in der Zeile des Namespaces für seinen neuesten Restore-Point, oder klappen Sie die Zeile auf
   und wählen Sie **Restore** an einem älteren.
3. Wählen Sie, was wiederhergestellt wird:
   - **Namespace, apps or PVCs**: siehe
     [Einen Namespace, Apps oder PVCs wiederherstellen](#restore-a-namespace-apps-or-pvcs);
   - **Files and folders of a PVC**: siehe [Dateien eines PVCs wiederherstellen](#restore-files-of-a-pvc);
   - **Objects: compare and pick**: siehe
     [Einzelne Objekte vergleichen und wiederherstellen](#compare-and-restore-single-objects).

Um einen ganzen Cluster wiederherzustellen, klappen Sie den Eintrag "Cluster-scoped objects" des Jobs für den ganzen
Cluster auf, wählen **Restore** an einem Restore-Point und dann **Whole cluster from this run** (siehe
[Einen ganzen Cluster wiederherstellen](#restore-a-whole-cluster)).

## Einen Namespace, Apps oder PVCs wiederherstellen {#restore-a-namespace-apps-or-pvcs}

1. Wählen Sie im Restore-Menü **Namespace, apps or PVCs**.
2. Wählen Sie unter **What to restore** **Whole namespace**, **Apps and workloads** oder **Single PVCs**, und wählen
   Sie aus, was Sie wollen (siehe unten).
3. Wählen Sie unter **Where** den **Cluster** und den **Target namespace**. Der Ziel-Namespace wird angelegt, wenn er
   nicht existiert.
4. Um vorhandene Objekte zu überschreiben, schalten Sie
   **Replace objects that exist with their state in the restore point** ein. Sonst bleiben sie, wie sie sind.
5. Prüfen Sie **Volumes in the target**: die StorageClass, in die jeder PVC kommt, wie seine Daten zurückkommen, und die
   Probleme und Warnungen, die unter der Tabelle stehen.
6. Wählen Sie **Start restore**. Die Konsole öffnet die Session des Restores.

![Einen Namespace wiederherstellen: der ganze Namespace, Apps und Workloads oder einzelne PVCs, in den Cluster, aus dem er kam, oder in einen anderen](images/namespace-restore.png)

Oben zeigt die Seite den Restore-Point: seine Zeit, seinen Job, seinen Cluster, wie viele Objekte und wie viele PVCs mit
Daten er enthält, und seine Konsistenz. Ein Hinweis dort sagt, welche Pod-Volumes darin sind und welche nicht (siehe
[Pod-Volumes](#pod-volumes)).

### Was wiederhergestellt wird {#what-to-restore}

- **Whole namespace:** jedes Objekt und die Daten seiner PVCs. Objekte, die Controller erzeugen, etwa die Pods eines
  StatefulSets, werden nicht wiederhergestellt; ihre Besitzer erzeugen sie neu.
- **Apps and workloads:** Wählen Sie Workloads, gruppiert nach ihrer App (das Label `app.kubernetes.io/instance`, sonst
  das Helm-Release, sonst das Label `app.kubernetes.io/name`). **Brings along** zeigt, was jede Workload braucht und
  mitbekommt:
  - die ConfigMaps und Secrets ihrer Volumes und ihrer Umgebung sowie ihre Pull-Secrets;
  - ihren ServiceAccount, mit den Roles und RoleBindings, die ihn nennen;
  - ihre PVCs mit ihren Daten;
  - die Services, die ihre Pods auswählen, und die Ingresses zu ihnen;
  - ihren HorizontalPodAutoscaler und ihre PodDisruptionBudgets.
- **Single PVCs:** Wählen Sie PVCs mit Daten. Im ursprünglichen Namespace kommt jeder neben dem Original unter einem
  neuen Namen zurück (**Restore as**, zum Beispiel `data-restored`); in einem anderen Namespace unter seinem eigenen
  Namen. Seine Workload wird nicht verändert. Um die Originale zu überschreiben, siehe
  [PVCs an Ort und Stelle ersetzen](#replace-pvcs-in-place).

### Was zurückkommt, und wie {#what-comes-back-and-how}

- Objekte werden in fester Reihenfolge wiederhergestellt: CRDs, der Namespace, StorageClasses, PVCs, Secrets,
  ConfigMaps, ServiceAccounts, Rollen, Services, Custom Resources, Workloads. Sie werden ohne die Felder
  wiederhergestellt, die der Cluster selbst setzt (uid, status, Owner-Referenzen und dergleichen).
- Was der Cluster selbst erzeugt, wird nicht wiederhergestellt: ServiceAccount-Tokens, die ConfigMap
  `kube-root-ca.crt` und der Default-ServiceAccount.
- In einem anderen Namespace folgen RoleBindings an die ServiceAccounts des Namespaces dem neuen Namen.
- PVCs mit Daten bekommen neue Volumes. Ein PVC mit Daten darf im Ziel-Namespace nicht existieren: Der Restore stoppt,
  bevor etwas geschrieben wird. Löschen Sie solche PVCs vorher (und stoppen Sie ihre Workloads), stellen Sie in einen
  anderen Namespace wieder her oder stellen Sie einzelne PVCs unter neuen Namen wieder her.
- Volume-Daten werden in ein neues Volume auf der ursprünglichen StorageClass geschrieben und dem PVC über einen
  Snapshot übergeben. Das braucht die [VolumeSnapshotClass](glossary.md#volumesnapshotclass) der Klasse; unter vSphere
  kostet es eine weitere vollständige Kopie des Volumes. Es kann bis zu 6 Stunden dauern, bis ein PVC gebunden ist.
- Ein Restore, der nicht fertig wird, entfernt, was er angelegt hat: einen Namespace, den er angelegt hat, mit allem
  darin; sonst jedes Objekt, das er angelegt hat.

## PVCs an Ort und Stelle ersetzen {#replace-pvcs-in-place}

Das überschreibt die Daten vorhandener PVCs mit denen des Restore-Points. Ihre Workloads stoppen kurz.

1. Wählen Sie im Restore-Menü **Namespace, apps or PVCs** und dann **Single PVCs**.
2. Wählen Sie die PVCs.
3. Schalten Sie **Replace the PVCs in place: their workloads are stopped for the swap and started again** ein.
4. Lesen Sie die Warnung und geben Sie zur Bestätigung den Namen des Namespaces ein.
5. Wählen Sie **Start restore**.

Der Restore schreibt zuerst die neuen Volumes, während die Workloads noch laufen. Dann skaliert er die Deployments,
StatefulSets, ReplicaSets oder ReplicationControllers, die die PVCs nutzen, auf 0, tauscht die PVCs aus und skaliert
die Workloads wieder hoch. Fällt der Server während des Austauschs aus, skaliert er sie wieder hoch, wenn er erneut
startet.

> [!WARNING]
> Ein Pod eines DaemonSets oder eines Jobs oder ein Pod ohne Controller, der einen der PVCs nutzt, stoppt den Restore,
> bevor sich etwas ändert. Wenn Fleet oder Argo CD die Replikate verwaltet, kann es die Workloads während des Austauschs
> hochskalieren.

## In einen anderen Cluster wiederherstellen {#restore-into-another-cluster}

Wählen Sie unter **Where** den anderen **Cluster**. backdafuckup passt dann an, was nur im alten Cluster eine Bedeutung
hat.

StorageClasses: Eine StorageClass des Backups, die das Ziel nicht hat, geht in die Default-Klasse des Ziels. Wählen Sie
unter **Volumes in the target** in **Goes into** eine andere Klasse pro StorageClass. StorageClasses des Backups werden
in einem anderen Cluster nicht angelegt.

Wie jedes Volume zurückkommt, zeigt die Spalte **Data**:
- **as a block volume**: Der CSI-Treiber der Zielklasse hat eine VolumeSnapshotClass (die als Default markierte, sonst
  die einzige). Die Daten kommen wie oben beschrieben zurück.
- **as files**: jede andere Klasse, zum Beispiel NFS oder local-path. Ein Mover-Pod im Ziel nimmt die Dateien entgegen,
  die backdafuckup aus dem gesicherten Volume liest. Nur ext- und XFS-Dateisysteme lassen sich so lesen. Besitzer,
  Modi und Zeiten kommen mit.
- **no such class**: Die Klasse existiert im Ziel nicht. Wählen Sie eine andere.
- **objects only**: Der PVC hat keine Daten im Restore-Point.

Der Weg über Dateien verliert einiges: Hardlinks werden zu Kopien, Sparse-Dateien werden vollständig geschrieben, und
erweiterte Attribute und ACLs bleiben zurück. Auf einem NFS-Export, der root auf nobody abbildet (`root_squash`), lassen
sich Besitzer nicht setzen; die Session sagt das einmal, und die Dateien gehören dem Benutzer des Exports.

Volumes, die Datei für Datei gesichert wurden, kommen immer als Dateien zurück, auch in denselben Cluster: als neues
Volume in der Größe des PVCs oder größer, wenn die Dateien mehr brauchen. FIFOs und Gerätedateien werden mit einer
Warnung ausgelassen.

Die Vorschau unter der Tabelle deckt ab, was Sie gewählt haben. Bevor etwas geschrieben wird, listet sie, was den
Restore stoppt, und sie warnt vor:
- Besitzern auf NFS und dem, was der Weg über Dateien verliert;
- CRDs, deren Operatoren nicht Teil des Restores sind;
- Priority-, Runtime- und Ingress-Klassen, die dem Ziel fehlen;
- Pods, die an Nodes des alten Clusters gebunden sind;
- Ingress-Hosts, deren DNS noch auf den alten Cluster zeigt.

In einem anderen Cluster ausgelassen werden:
- Finalizer;
- was die Plattformen des Quell-Clusters erzeugt haben, und die Labels und Annotationen, die sie für sich selbst setzen,
  zum Beispiel die Projekt-RoleBindings und Projektfelder von Rancher (siehe [Plattformen](kubernetes.md#platforms));
- Objekte einer API, die eine Plattform installiert, wenn das Ziel diese API nicht hat (in der Vorschau und im Log
  genannt);
- `loadBalancerIP` und `externalIPs` eines Services;
- statische PersistentVolumes, zum Beispiel eines NFS-Exports: Ihre PVCs bekommen neue Volumes, damit die beiden
  Cluster die Daten nicht teilen.

## Einen ganzen Cluster wiederherstellen {#restore-a-whole-cluster}

Ein Lauf eines Jobs für den ganzen Cluster hat einen Restore-Point "Cluster-scoped objects" und einen Restore-Point pro
Namespace. Daraus stellen Sie die clusterweiten Objekte und dann die Namespaces Ihrer Wahl wieder her, in den
gesicherten Cluster oder in einen anderen.

1. Klappen Sie in **Backups & Restore** den Eintrag "Cluster-scoped objects" des Jobs auf.
2. Wählen Sie **Restore** am gewünschten Lauf und dann **Whole cluster from this run**.
3. Wählen Sie unter **Where** den **Cluster**. Schalten Sie
   **Replace objects that exist with their state in the run** ein, um vorhandene Objekte zu überschreiben.
4. Ordnen Sie die StorageClasses unter **Goes into** zu, wenn dem Ziel welche fehlen.
5. Entfernen Sie unter **Namespaces** die Haken bei den Namespaces, die Sie nicht wollen. Zuerst sind alle gewählt.
   **To look at** zeigt die Probleme und Warnungen jedes Namespaces, so wie die Vorschau des Namespace-Restores sie
   zeigt.
6. Wählen Sie **Restore the cluster**.

Der Restore läuft in dieser Reihenfolge:
1. Er prüft, ob das Konto des Clusters Rollen binden und eskalieren darf. Fehlt dieses Recht, wenden Sie das aktuelle
   Setup-Manifest mit der Restore-Rolle an.
2. CRDs, und er wartet, bis der Cluster sie annimmt.
3. ClusterRoles, ClusterRoleBindings, die Klassen, dann die clusterweiten Objekte der CRDs.
4. Jeder Namespace, als eigene Aufgabe.

Nicht angelegt werden:
- Objekte, die existieren, außer Sie ersetzen sie;
- eine StorageClass, die die Zuordnung ersetzt;
- eine zweite Default-StorageClass, -IngressClass oder -VolumeSnapshotClass oder eine zweite globale
  Default-PriorityClass;
- VolumeSnapshotClasses, wenn das Ziel keine Volume-Snapshots bietet (seine Volumes kommen dann als Dateien zurück);
- Webhook-Konfigurationen. Mit einer alten CA könnten sie den ganzen Cluster blockieren. Sie stehen mit den Services,
  die sie aufrufen, im Log; ihre Operatoren erzeugen sie neu, sobald ihre Namespaces zurück sind.

Ein Namespace, dessen Backup in diesem Lauf fehlgeschlagen ist, kommt aus seinem neuesten älteren Restore-Point. Die
Liste markiert ihn mit **from** und dem Datum dieses Restore-Points, und das Log warnt davor.

Schlägt der clusterweite Schritt fehl (kein Recht, Rollen zu binden, ein unlesbarer Restore-Point, der Cluster nicht
erreichbar), werden die Namespaces nicht wiederhergestellt. Einzelne Objekte, die fehlschlagen, sind Warnungen: Die
Namespaces folgen, und die Session endet mindestens mit **Warning**.

## Einzelne Objekte vergleichen und wiederherstellen {#compare-and-restore-single-objects}

1. Wählen Sie im Restore-Menü **Objects: compare and pick**. Die Seite listet die Objekte des Restore-Points.
2. Wählen Sie **Compare with the cluster**. Jedes Objekt ist jetzt **same**, **changed**, **deleted since** oder
   **new since**. Filtern Sie die Liste mit **Changed**, **Deleted since**, **New since** oder **Same**, nach **Kind**
   oder mit **Filter by name**.
3. Wählen Sie den Namen eines Objekts, um es **In the restore point** und **In the cluster now** nebeneinander zu sehen.
   Secrets zeigen nur ihre Schlüssel.
4. Wählen Sie die Objekte, die wiederhergestellt werden sollen. Objekte, die ihr Controller erzeugt hat, und Objekte,
   die nur im Cluster existieren, lassen sich nicht wählen.
5. Um vorhandene Objekte zu überschreiben, schalten Sie
   **Replace objects that exist with their state in the restore point** ein.
6. Wählen Sie den Restore-Knopf unter der Liste. Er sagt, wie viele Objekte er wiederherstellt, zum Beispiel
   "Restore 3 object(s)".

![Die Objekte des Restore-Points eines Namespaces im Vergleich mit dem Cluster: was sich geändert hat, was seitdem gelöscht wurde und was neu ist](images/namespace-objects.png)

Die Objekte kommen genau so zurück, wie sie gespeichert wurden, in den Namespace des Restore-Points, ohne das, was sie
brauchen. PVCs mit Daten kommen nur zurück, wenn sie nicht existieren; stellen Sie sie sonst mit **Single PVCs** wieder
her. Um eine Workload mit allem zu holen, was sie braucht, verwenden Sie stattdessen **Apps and workloads**.

Eine Änderung der Deployment-Revision-Annotation oder des Volume-Namens eines PVCs zählt nicht als Änderung.

## Dateien eines PVCs wiederherstellen {#restore-files-of-a-pvc}

1. Wählen Sie im Restore-Menü **Files and folders of a PVC**.
2. Wählen Sie links ein Volume und navigieren Sie zu den Dateien und Ordnern. Wählen Sie sie in der Liste.
3. Um sie herunterzuladen, wählen Sie **Download** (eine Datei so, wie sie ist, mehrere als ZIP-Datei).
4. Um sie zurückzuschreiben, wählen Sie **Restore…** und ein Ziel:
   - **Back into the PVC**, gefolgt vom Namen des PVCs: die Voreinstellung;
   - **Copy to a network share (SMB)**: wie bei VMs, siehe [Dateien und Ordner](file-restore.md).
5. Wählen Sie für den PVC **Original location** oder **Another folder in the PVC** und dessen **Folder in the PVC**.
6. Wählen Sie **Replace existing files** oder **Keep existing files and restore as RESTORED-\<name\>**.
7. Lassen Sie **Restore owner and group from the backup** eingeschaltet, oder schalten Sie es aus, damit jeder Eintrag
   den Besitzer und die Gruppe des Ordners bekommt, in den er kommt.
8. Wählen Sie **Restore**. Das Session-Log listet jeden Eintrag, der sich nicht schreiben ließ.

Der Dateibrowser liest ext4- oder XFS-Dateisysteme, die das ganze Volume ausfüllen. Ein Volume, das Datei für Datei
gesichert wurde, wird über seine eigene Dateiliste durchsucht, gleich welches Dateisystem es hatte.

Wie die Dateien geschrieben werden: Ein Mover-Pod startet im eigenen Namespace des PVCs und hängt den PVC neben der
Workload ein, auf dem Node der Pods, die ihn nutzen (bei ReadWriteMany auf einem beliebigen). Die Workload läuft weiter.
Jede Datei wird unter einem temporären Namen geschrieben und ersetzt die alte erst, wenn sie vollständig ist, mit ihrem
Besitzer, Modus und ihren Zeiten. Nichts wird durch einen symbolischen Link oder außerhalb des Volumes geschrieben.
Dateimodi kommen aus dem Backup.

Diese Restores werden abgelehnt, bevor etwas angelegt wird; laden Sie die Dateien stattdessen herunter:
- Der Namespace erzwingt das Pod-Security-Level "restricted" (der Mover-Pod läuft als root mit dem Recht, Besitzer zu
  setzen).
- Der PVC ist ein Block-Volume.
- Der PVC ist ReadWriteOncePod und in Gebrauch. Skalieren Sie die Workload für den Restore auf 0 oder laden Sie die
  Dateien herunter.

> [!NOTE]
> Auf Nodes, deren SELinux-Richtlinie jedem Pod ein eigenes Label gibt, wird dem Mover-Pod der Zugriff auf das Volume
> verweigert. Laden Sie die Dateien dort herunter.

## Pod-Volumes {#pod-volumes}

Pod-Volumes, die keine PVCs sind, etwa emptyDirs, kommen nur als Dateien zurück. Wenn der Restore-Point sie enthält,
hat seine Volume-Liste in **Files and folders of a PVC** sie auch. Stellen Sie sie mit
**Into a PVC of the namespace (mover pod)** wieder her: Nennen Sie einen **PVC** des Namespaces und einen
**Folder in the PVC**. Der PVC muss gebunden sein. Sie können sie auch herunterladen oder auf eine Freigabe kopieren.

Ein Namespace-Restore startet die Pods mit leeren Pod-Volumes, weil ein emptyDir nur so lange lebt wie sein Pod.
backdafuckup verändert die Workloads nicht. Der Hinweis oben in **Namespace, apps or PVCs** nennt die Pod-Volumes, deren
Dateien im Restore-Point sind, und die, deren Dateien es nicht sind.

Was Container in ihre eigenen Dateisysteme geschrieben haben, wird nie gesichert.
