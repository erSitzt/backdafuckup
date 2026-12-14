---
audience: [everyone]
group: reference
order: 100
translated-from: 59d3c78900c9
---
# Glossar

## Active Full {#active-full}

Ein Vollbackup auf Anforderung: Der Job liest jeden Datenträger vollständig statt nur das, was sich geändert hat.

Nutzen Sie es, wenn eine Kette neu beginnen soll, zum Beispiel nach einem ausgefallenen Datenträger oder wenn die
Änderungsverfolgung zurückgesetzt wurde. Ein normaler Lauf liest nur die Änderungen; beide Arten von Restore-Point sind
jede für sich vollständig.

## API-Token {#api-token}

Ein Geheimnis, das ein Skript oder Werkzeug statt eines Passworts sendet; es handelt als der Benutzer, der es angelegt
hat, mit dessen Rolle.

Sie legen Tokens unter **API Tokens** an; ein Token wird nur einmal angezeigt. Ein Metrik-Token liest die Metriken und
sonst nichts. Siehe [API und API-Tokens](api.md).

## Anwendungskonsistent {#application-consistent}

Ein Backup, bei dem die Anwendungen in der VM alles auf den Datenträger geschrieben hatten, als der Snapshot entstand.

Der Gast-Agent bittet Windows ([VSS](#vss)), die Anwendungen kurz anzuhalten. Ein Restore eines solchen Backups startet
wie nach einem sauberen Herunterfahren. Vergleichen Sie [absturzkonsistent](#crash-consistent).

## Array-Snapshot {#array-snapshot}

Ein Snapshot, den ein Storage-Array von einem ganzen Volume macht; backdafuckup kann die Datenträger einer VM daraus
lesen, sodass der VM-Snapshot nur Sekunden besteht.

Siehe [Backup aus Storage-Snapshots](storage-snapshots.md).

## Backup-Hooks {#backup-hooks}

Befehle, die in einem Pod vor und nach dem Erfassen seiner Volumes laufen, damit die Anwendung vorher alles auf den
Datenträger schreibt.

backdafuckup liest die Hook-Annotationen von Velero am Pod. Siehe [Kubernetes-Cluster](kubernetes.md).

## Backup-Job {#backup-job}

Was gesichert wird, wohin und wann: eine Menge von VMs, Namespaces oder Computern, ein Repository und ein Zeitplan.

Siehe [Backup-Jobs](backup-jobs.md).

## Backup-Proxy {#backup-proxy}

Eine Maschine, die für den Backup-Server Datenträger liest und Backups schreibt, nah an den Daten.

Ein Proxy kann Repositories auf seinem eigenen Speicher halten, sodass die Backup-Daten nicht über den Backup-Server
laufen. Siehe [Backup-Proxys](proxies.md).

## CBT {#cbt}

Changed Block Tracking (Änderungsverfolgung): Der Hypervisor merkt sich, welche Teile eines Datenträgers sich seit dem
letzten Backup geändert haben.

Damit liest ein inkrementelles Backup nur die geänderten Teile. Das Verschieben einer VM auf anderen Speicher kann die
Verfolgung zurücksetzen; das nächste Backup liest dann einmal den ganzen Datenträger.

## Kette {#chain}

Die Restore-Points eines Jobs von einer VM, einem Computer oder einem Kubernetes-Namespace, zusammen mit den
SQL-Server-Backups dieser VM.

In einem Scale-out-Repository liegt eine Kette auf einem [Extent](#extent), weil inkrementelle Backups die Daten des
Restore-Points vor ihnen wiederverwenden.

## Copy-Job {#copy-job}

Ein Job, der die Restore-Points von Backup-Jobs in ein anderes Repository kopiert, mit eigener Aufbewahrung.

Siehe [Backup-Copy-Jobs](copy-jobs.md).

## Absturzkonsistent {#crash-consistent}

Ein Backup ohne die Mithilfe der Anwendungen, wie nach dem Ziehen des Netzsteckers.

Die meisten Anwendungen und Dateisysteme erholen sich davon, aber laufende Transaktionen können verloren gehen.
Vergleichen Sie [anwendungskonsistent](#application-consistent).

## Extent {#extent}

Ein Verzeichnis eines Scale-out-Repositorys, auf einem eigenen Volume des Backup-Servers oder eines Backup-Proxys.

Jobs schreiben in das Scale-out-Repository, und es entscheidet, auf welchem Extent jede Kette liegt. Siehe
[Scale-out-Repositories](scale-out.md).

## Gastzustandsdatei {#guest-state-file}

Die Datei, in der Hyper-V die UEFI-Variablen und den vTPM einer VM aufbewahrt (`.vmgs`).

backdafuckup sichert sie aus dem Recovery-Checkpoint, damit ein Restore der VM ihre Secure-Boot-Schlüssel und
Booteinträge zurückgibt. Siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## HotAdd {#hotadd}

Die Art, wie ein vSphere-Backup-Proxy die Datenträger einer VM liest und schreibt: Der Datenträger wird an die Proxy-VM
gehängt, solange er gelesen oder geschrieben wird.

Vom Datenträger wird nichts auf den Proxy kopiert, aber der Proxy muss den Datastore des Datenträgers sehen. Siehe
[VMware vSphere](vsphere.md).

## Host-Agent {#host-agent}

Der backdafuckup-Agent auf einem Hyper-V-Host: Er erstellt dort die Checkpoints und liest und schreibt die Datenträger
der VMs für den Backup-Server.

Es ist der Proxy-Agent für Windows; der Server installiert ihn über SMB. Siehe [Microsoft Hyper-V](hyper-v.md#host-agents).

## Host-Objekt {#host-object}

Der Eintrag auf einem Storage-Array, der die iSCSI-Initiatoren einer Maschine nennt. Das Array stellt Volumes und
Snapshots nur Host-Objekten bereit.

Siehe [Storage-Systeme](storage-systems.md).

## Inkrementell {#incremental}

Ein Backup, das nur liest, was sich seit dem letzten geändert hat.

In backdafuckup ist trotzdem jeder Restore-Point für sich vollständig: Sie stellen ihn ohne seine Vorgänger wieder her.

## Instant Recovery {#instant-recovery}

Eine VM, oder einen physischen Computer als VM, innerhalb von Minuten direkt aus einem Restore-Point starten, bevor
etwas kopiert ist.

Der Backup-Server stellt die Datenträger per NFS bereit und hält die Schreibzugriffe der VM getrennt; **Migrate**
verschiebt die VM im laufenden Betrieb auf den Produktionsspeicher. Siehe [Instant Recovery](instant-recovery.md).

## Key Provider {#key-provider}

Die Quelle der Schlüssel, mit denen vCenter VMs verschlüsselt: ein Key-Management-Server (KMS) oder der eigene native
Key Provider des vCenters.

Ein vTPM braucht ein verschlüsseltes VM-Verzeichnis. Ein Restore bringt den vTPM nur mit seinem Inhalt zurück, solange
der Key Provider den Schlüssel der VM noch hat. Siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## Schlüsselbund {#key-ring}

Die Schlüssel, mit denen der Backup-Server die Passwörter und Geheimnisse verschlüsselt, die er speichert.

Er liegt im Datenverzeichnis des Servers. Exportieren Sie ihn in eine Datei, die mit einer Passphrase verschlüsselt
ist, sonst muss nach dem Verlust des Servers jedes gespeicherte Passwort neu eingegeben werden. Siehe
[Den Schlüsselbund exportieren](server.md#export-the-key-ring).

## Log-Kette {#log-chain}

Die lückenlose Folge der Transaktionslog-Backups einer SQL-Server-Datenbank seit einem Vollbackup; mit ihr lässt sich
die Datenbank auf jede Sekunde wiederherstellen.

Das Log-Backup eines anderen Werkzeugs, ein Restore über die Datenbank oder ein fehlendes Log-Backup unterbricht sie;
das nächste Vollbackup beginnt sie neu. Siehe [SQL-Server-Datenbanken](sql-server.md).

## Verwaltete Proxy-VM {#managed-proxy-vm}

Eine Backup-Proxy-VM, die der Backup-Server selbst in einem vCenter bereitstellt, wenn ein Lauf keinen Proxy findet, der
die Datenträger per HotAdd anhängen kann, und wieder entfernt, wenn sie nicht mehr gebraucht wird.

Sie läuft mit dem Debian-Cloud-Image und dem Proxy-Agenten; niemand muss sie installieren oder sich dort anmelden. Siehe
[Verwaltete Proxy-VMs](vsphere.md#managed-proxy-vms).

## Media-Pool {#media-pool}

Die Tapes einer Library, die für einen Zweck verwendet werden, mit Regeln für neue Sets, Aufbewahrung und
Verschlüsselung.

Siehe [Tape](tape.md).

## Media-Set {#media-set}

Die Tapes, die ein Media-Pool während eines Zeitraums beschreibt. Jeder Datenblock wird einmal pro Set geschrieben,
sodass ein Restore nur Tapes eines Sets braucht.

Ein neues Set beginnt nach der Regel des Pools (bei jedem Lauf, täglich, wöchentlich, monatlich oder nie). Ein
abgeschlossenes Set wird für die Aufbewahrung des Pools behalten, danach werden seine Tapes wiederverwendet.

## Mover-Pod {#mover-pod}

Ein kurzlebiger Container, den backdafuckup in einem Kubernetes-Cluster startet, um die Daten eines Volumes zu lesen
oder zu schreiben.

Er läuft mit dem Mover-Image aus Ihrer Registry und wird entfernt, wenn die Session endet.

## NBD {#nbd}

Network Block Device: die Art, wie backdafuckup die Datenträger einer VM über das Netzwerk von einem XCP-ng-Host liest.

Siehe [XCP-ng- und XenServer-Pools](xcp-ng-pools.md).

## Node-Agent {#node-agent}

Ein optionales DaemonSet in einem Kubernetes-Cluster, das Pod-Volumes und CSI-Volumes ohne Snapshots dort liest, wo
das Kubelet sie eingehängt hat.

Es meldet auch die Nutzungszahlen der Kubelets. Siehe [Kubernetes-Cluster](kubernetes.md).

## Objektgruppe {#object-group}

Eine Menge von VMs, Computern und SQL-Server-Instanzen, auf der ein Benutzer eine eigene Rolle haben kann, zum Beispiel
Restore operator nur für die VMs eines Teams.

Mitglieder werden von Hand gewählt oder über Regeln gefunden: ein Namensmuster, ein XCP-ng-Tag, ein vSphere-Ordner,
jede VM einer Verbindung, jeder Computer. Siehe [Benutzer, Rollen und Anmeldung](users-and-roles.md).

## Bereitstellen (Publish) {#publish}

Eine SQL-Server-Datenbank direkt aus einem Backup für eine Weile an eine Instanz anhängen, ohne sie vorher zu kopieren.

Änderungen gehen in ein temporäres Overlay und werden verworfen, wenn die Bereitstellung endet. Siehe
[SQL-Server-Datenbanken bereitstellen](sql-publishing.md).

## PVC {#pvc}

Ein PersistentVolumeClaim: die Anforderung eines Volumes durch eine Kubernetes-Workload. backdafuckup sichert seine
Daten zusammen mit den Objekten des Namespaces.

Die Daten werden über einen CSI-Snapshot gelesen, Datei für Datei, oder gar nicht („objects only“). Siehe
[Kubernetes-Cluster](kubernetes.md).

## RCT {#rct}

Resilient Change Tracking: Hyper-V merkt sich, welche Blöcke einer VHDX-Datei sich seit einem
[Referenzpunkt](#reference-point) geändert haben.

Damit liest ein inkrementelles Backup einer Hyper-V-VM nur die geänderten Blöcke. Siehe
[Microsoft Hyper-V](hyper-v.md#what-a-hyper-v-backup-does).

## Recovery-Checkpoint {#recovery-checkpoint}

Ein Hyper-V-Checkpoint für Backups: Die Datenträger der VM werden zu einem Zeitpunkt eingefroren, während die VM
weiterläuft.

backdafuckup liest die eingefrorenen Datenträger und macht den Checkpoint danach zu einem [Referenzpunkt](#reference-point).

## Referenzpunkt {#reference-point}

Was von einem Recovery-Checkpoint bleibt, nachdem Hyper-V seine Dateien zurückgeführt hat: die Marke, ab der
[RCT](#rct) die Änderungen meldet.

Er belegt keinen eigenen Speicherplatz. backdafuckup behält pro VM den des neuesten Backups.

## Repository {#repository}

Der Ort, an dem Backups dedupliziert und komprimiert gespeichert werden: ein Verzeichnis auf dem Backup-Server oder auf
einem Backup-Proxy, ein S3-Bucket oder mehrere Volumes zusammen als Scale-out-Repository.

Siehe [Repositories](repositories.md).

## Repository-Datenträger {#repository-disk}

Eine leere LUN Ihres Speichers, die ein Backup-Proxy als Datenträger für Repositories vorbereitet hat.

Der Agent des Proxys verbindet sie beim Start, formatiert sie und hängt sie ein; niemand muss sich am Proxy anmelden.
Siehe [Backup-Proxys](proxies.md).

## Restore-Point {#restore-point}

Der Zustand einer VM, eines Namespaces oder eines Computers zum Zeitpunkt eines Backups.

Sie stellen aus einem Restore-Point wieder her: die ganze Maschine, Dateien und Ordner, Datenbanken oder
Verzeichnisobjekte.

## Aufbewahrung {#retention}

Wie viele Restore-Points ein Job behält: die neuesten und wahlweise den jeweils neuesten einiger zurückliegender Wochen,
Monate und Jahre.

Sie gilt für jede VM, jeden Computer und jeden Namespace einzeln; ältere Restore-Points werden nach jedem Lauf gelöscht.

## Scale-out-Repository {#scale-out-repository}

Mehrere Verzeichnis-Repositories auf verschiedenen Volumes, die Jobs als ein Repository nutzen.

Jeder Teil ist ein [Extent](#extent); Daten werden nur innerhalb eines Extents dedupliziert. Siehe
[Scale-out-Repositories](scale-out.md).

## Session {#session}

Ein Lauf von etwas: ein Backup-Job, ein Restore, eine Prüfung oder Wartung. **History** listet jede Session mit ihrem
Log.

Siehe [History und Sessions](history.md).

## SQL-Server-Snapshot {#sql-server-snapshot}

Ein Backup-Verfahren für SQL Server 2022 und neuer: SQL Server hält die Schreibzugriffe seiner Datenbanken an, während
der VM-Snapshot entsteht, und verbucht ihn als Backup.

Seine Restore-Points sind die Basis für Log-Backups und für das Bereitstellen von den **SQL Server**-Seiten aus; andere
VMs nutzen [VSS](#vss). Siehe [Gast-Agenten](guest-agents.md).

## UEFI-Variablen {#uefi-variables}

Was die Firmware einer UEFI-VM zwischen den Starts aufbewahrt: die Secure-Boot-Schlüssel (PK, KEK, db, dbx) und die
Booteinträge.

vSphere hält sie in der NVRAM-Datei der VM, XCP-ng in der Konfiguration der VM, Hyper-V in der
[Gastzustandsdatei](#guest-state-file). backdafuckup sichert sie mit dem Restore-Point und schreibt sie vor dem ersten
Start der wiederhergestellten VM zurück. Siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## VolumeSnapshotClass {#volumesnapshotclass}

Das Kubernetes-Objekt, das einem CSI-Treiber sagt, wie er Volume-Snapshots macht. backdafuckup sichert einen PVC nur
dann über einen Snapshot, wenn sein Treiber eines hat.

Legen Sie eines pro CSI-Treiber an, mit `deletionPolicy: Delete`. Siehe [Kubernetes-Cluster](kubernetes.md).

## VSS {#vss}

Volume Shadow Copy Service: der Windows-Dienst, der Anwendungen wie SQL Server bittet, ihre Daten auf den Datenträger
zu schreiben und neue Schreibzugriffe zurückzuhalten, während ein Snapshot entsteht.

Der Gast-Agent nutzt ihn für anwendungskonsistente VM-Backups und für Computer-Backups. Siehe
[Gast-Agenten](guest-agents.md).

## vTPM {#vtpm}

Ein virtuelles Trusted Platform Module: Es hält Schlüssel des Gasts, etwa die von BitLocker und Windows Hello.

Ein Restore bringt seinen Inhalt nur zurück, wo die Plattform den Schlüssel noch hat, der ihn schützt; sonst bekommt die
VM einen neuen, leeren vTPM, und BitLocker fragt unter Umständen nach seinem Wiederherstellungsschlüssel. Siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

## WORM {#worm}

Write Once, Read Many: Tape-Kassetten, die sich nicht überschreiben oder löschen lassen.

Ein Media-Pool kann ausschließlich WORM-Tapes nehmen; backdafuckup verwendet sie nie wieder. Siehe [Tape](tape.md).
