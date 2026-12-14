---
audience: [administrator]
group: reference
order: 10
translated-from: 319e8a108ca6
---
# Voraussetzungen und Netzwerk-Ports

Dieses Kapitel listet, was der Backup-Server, die Quellen, die Gast-Agenten und die Backup-Proxys brauchen und welche
Netzwerkverbindungen offen sein müssen. Es richtet sich an Administratoren, die eine Installation planen. Die
Installation selbst steht in [Installation](installation.md).

## Der Backup-Server {#the-backup-server}

| Punkt | Voraussetzung |
|---|---|
| Maschine | Linux mit systemd oder Windows Server; x64. Eine VM oder eine eigene Maschine. Nicht die Steuerdomäne (dom0) eines XCP-ng-Hosts. |
| .NET | Keines, wenn der Server eigenständig (self-contained) gebaut wird, wie in [Installation](installation.md). Sonst die ASP\.NET Core 10 Runtime. |
| PostgreSQL | Version 15 oder neuer, für den Katalog: Jobs, Restore-Points, History. Meist auf derselben Maschine. |
| Speicher für Repositories | Ein Verzeichnis auf einem Volume, das auf dem Server eingehängt ist, zum Beispiel eine iSCSI-LUN. Repositories können auch auf Backup-Proxys oder auf S3-kompatiblem Objektspeicher liegen (siehe [Repositories](repositories.md)). |
| Namensauflösung | DNS für die Hostnamen von Pools, vCentern, Hosts, Freigaben und VMs. |

## Quellen {#sources}

### XCP-ng und XenServer {#xcp-ng-and-xenserver}

| Punkt | Voraussetzung |
|---|---|
| Pool | XCP-ng 8.3 oder XenServer 8. |
| Konto | Ein Pool-Administratorkonto für die Verbindung (siehe [Konten und Berechtigungen](permissions.md#xcp-ng-and-xenserver-pools)). |
| NBD-Netzwerk | Empfohlen: ein Pool-Netzwerk mit dem Zweck NBD, das der Backup-Server erreicht. Ohne es nutzen Backups den langsameren HTTP-Export, der jedes Mal den ganzen belegten Datenträger liest. Siehe [XCP-ng- und XenServer-Pools](xcp-ng-pools.md). |

### VMware vSphere {#vmware-vsphere}

| Punkt | Voraussetzung |
|---|---|
| vCenter Server | 7.0 oder neuer. Ein einzelner ESXi-Host wird abgelehnt: Snapshots, Changed Block Tracking und HotAdd brauchen vCenter. Die Lizenz muss die vSphere-API erlauben (der kostenlose ESXi erlaubt sie nicht). |
| Konto | Ein Single-Sign-on-Benutzer des vCenters mit den Rechten in [vCenter-Konto](permissions.md#vcenter-account). |
| Backup-Proxy | Mindestens eine Linux-VM (x64, jede Distribution mit systemd) im vCenter. Siehe [Backup-Proxys](#backup-proxies). |
| VMs | Hardwareversion 7 oder neuer, für Changed Block Tracking. VMware Tools für die Gastverarbeitung ohne den Agenten, für die Installation des Agenten über die Tools und für die Adressen der Gäste. |

### Microsoft Hyper-V {#microsoft-hyper-v}

| Punkt | Voraussetzung |
|---|---|
| Hyper-V-Hosts | Windows Server 2016 oder neuer, einzeln oder als Knoten eines Failover-Clusters. |
| Host-Agent | Der Proxy-Agent für Windows auf jedem Host. Der Server installiert ihn über SMB mit einem Windows-Konto, das auf den Hosts Administrator ist. Siehe [Microsoft Hyper-V](hyper-v.md#host-agents). |
| VMs | Datenträger als VHDX-Dateien, für Resilient Change Tracking; VHD-Dateien werden jedes Mal ganz gelesen, Pass-through-Datenträger bleiben außen vor. Der Integrationsdienst **Backup (volume shadow copy)** für anwendungskonsistente Backups ohne den Agenten. |

### Kubernetes-Cluster {#kubernetes-clusters}

| Punkt | Voraussetzung |
|---|---|
| Cluster | Entweder erreicht der Backup-Server den API-Server, oder die Pods des Clusters erreichen den Backup-Server (ein Agent im Cluster verbindet sich nach außen). Gebaut für RKE2 auf vSphere mit dem vSphere-CSI-Treiber; jeder CSI-Treiber mit Volume-Snapshots funktioniert genauso. |
| Volume-Snapshots | Die Snapshot-CRDs und der Snapshot-Controller (RKE2 bringt beides mit), der Snapshotter des CSI-Treibers und eine VolumeSnapshotClass für den Treiber mit `deletionPolicy: Delete`. Volumes auf NFS, hostPath und lokalen PVs werden ohne Snapshots Datei für Datei gesichert; CSI-Volumes ohne Snapshot-Klasse nur mit dem optionalen Node-Agenten. |
| vSphere CSI | Version 3.5 oder neuer. vSphere erlaubt standardmäßig 3 Snapshots je Volume; backdafuckup behält einen Snapshot nur, solange sein Volume gelesen wird. |
| Container-Registry | Für das Mover-Image: erreichbar für den Backup-Server (Push) und für die Nodes des Clusters (Pull). |
| Server-Adresse | Festgelegt unter **Backup Infrastructure → Guest Agents**, **Settings**: Die Mover-Pods verbinden sich mit ihr, wie die Gast-Agenten. |

Siehe [Kubernetes-Cluster](kubernetes.md).

### Physische Computer {#physical-computers}

| Punkt | Voraussetzung |
|---|---|
| Computer | Windows, mit dem Gast-Agenten (siehe [Gast-Agenten](#guest-agents)). Dynamische Datenträger und Speicherplätze (Storage Spaces) werden bei Backups ausgelassen. |
| Netzwerk | Der Computer erreicht den Backup-Server auf TCP 9555. Für die Push-Installation erreicht der Server den Computer auf TCP 445. |

Siehe [Physische Computer](computers.md).

## Gast-Agenten {#guest-agents}

Der Gast-Agent macht Backups von Windows-VMs anwendungskonsistent und sichert physische Computer.

| Punkt | Voraussetzung |
|---|---|
| Windows | Windows Server 2016 oder neuer, oder Windows 10 oder 11. Ältere Systeme wie Windows Server 2012 R2 brauchen ein installiertes .NET Framework 4.8. |
| Netzwerk | Die VM oder der Computer erreicht den Backup-Server über HTTPS auf TCP 9555. Der Agent verbindet sich nur nach außen; im Gast muss nichts geöffnet werden. |
| Gast-Tools | Unter XCP-ng melden die XCP-ng oder Citrix VM Tools die Adressen der VM, die die Push-Installation nutzt. Unter vSphere die VMware Tools. |
| Push-Installation | Der Server erreicht die VM auf TCP 445 (SMB) und hat ein Windows-Administratorkonto für sie. |

Siehe [Gast-Agenten und anwendungskonsistente Backups](guest-agents.md).

## Backup-Proxys {#backup-proxies}

| Art | Voraussetzung |
|---|---|
| Linux-Proxy | x64 mit systemd; 2 vCPUs und 2–4 GB Arbeitsspeicher reichen. Er erreicht den Backup-Server auf TCP 9555. Als VM für vSphere: die erweiterte Einstellung `disk.EnableUUID = TRUE`, ein paravirtueller SCSI-Controller mit freien Plätzen für per HotAdd angehängte Datenträger und Zugriff auf die Datastores der VMs, die er bedient. |
| Linux-Proxy für Storage-Snapshots | Zusätzlich `open-iscsi` installiert und ein Weg zu den iSCSI-Adressen des Storage-Systems (TCP 3260). |
| Windows-Proxy | Nur für Backups aus Storage-Snapshots: Windows Server 2019 oder neuer, x64, mit verbundenen iSCSI-Sessions zu den Storage-Systemen und einem Host-Objekt auf jedem Storage-System. Er erreicht den Backup-Server auf TCP 9555. |

Siehe [Backup-Proxys](proxies.md) und [Backup aus Storage-Snapshots](storage-snapshots.md).

## Netzwerk-Ports {#network-ports}

Die Tabellen listen jede Verbindung von der Seite aus, die sie öffnet. „Nur ausgehend“ heißt, dass die andere Seite
keinen offenen Port braucht.

### Die Konsole und der Server selbst {#the-console-and-the-server-itself}

| Von → nach | Port | Wofür |
|---|---|---|
| Browser → Backup-Server | TCP 9555 (HTTPS) | Die Konsole und die API. |
| Prometheus → Backup-Server | TCP 9555 (HTTPS) | Metriken unter `/metrics`, mit einem Metrik-Token. |
| Backup-Server → PostgreSQL | TCP 5432 | Der Katalog, meist auf derselben Maschine. |
| Backup-Server → Domain Controller | TCP 636 (LDAPS) oder TCP 389 (StartTLS) | Anmeldung über Active Directory, wenn Sie sie nutzen. |
| Backup-Server und Browser → Identity Provider | HTTPS | Anmeldung über einen Identity Provider, wenn Sie sie nutzen. |

### Gast-Agenten, Backup-Proxys und Tape-Agenten {#guest-agents-backup-proxies-and-tape-agents}

| Von → nach | Port | Wofür |
|---|---|---|
| Gast-Agent → Backup-Server | TCP 9555 (HTTPS) | Die Verbindung des Agenten, sein Selbst-Update und das Wiederherstellen von Dateien in Windows-VMs und Computer. Nur ausgehend. |
| Backup-Server → Windows-VMs und Computer | TCP 445 (SMB) | Push-Installation des Agenten. |
| Backup-Proxy → Backup-Server | TCP 9555 (HTTPS, WebSockets) | Die Steuerverbindung des Proxys, Datenträgerdaten und seine Repository-Verbindung. Nur ausgehend. |
| Backup-Proxy → Backup-Proxy | TCP 9556 | Der Datenport: Backups und Kopien von einem Proxy direkt in ein Repository auf einem anderen. Nur offen, solange der empfangende Proxy Repositories hält. |
| Computer (Agent) → Backup-Proxy | TCP 9556 | Computer-Backups direkt in ein Repository auf dem Proxy. Ohne ihn gehen die Daten über den Backup-Server. |
| Tape-Agent → Backup-Server | TCP 9555 (HTTPS) | Die Verbindung des Tape-Agenten. Nur ausgehend. |

### XCP-ng- und XenServer-Hosts {#xcp-ng-and-xenserver-hosts}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → Hosts | TCP 443 (HTTPS) | Die API des Pools, der HTTP-Export, Uploads beim Restore. |
| Backup-Server → Hosts im NBD-Netzwerk | TCP 10809 (TLS) | Datenträger über NBD lesen. |
| Backup-Proxy → Hosts im NBD-Netzwerk | TCP 10809 (TLS) | Ein Proxy, der das Repository des Jobs hält, liest die Datenträger selbst. |

### vCenter- und ESXi-Hosts {#vcenter-and-esxi-hosts}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → vCenter | TCP 443 (HTTPS) | Die vSphere-API. |
| Backup-Server → ESXi-Hosts | TCP 443 (HTTPS) | Die UEFI-Variablen der VMs; der Agent über VMware Tools. |
| Backup-Proxy → Backup-Server | TCP 9555 (HTTPS, WebSockets) | Die Datenträgerdaten. Nur ausgehend. |

### Hyper-V-Hosts {#hyper-v-hosts}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → Hyper-V-Hosts | TCP 445 (SMB) | Nur für die Installation des Host-Agenten. |
| Host-Agent → Backup-Server | TCP 9555 (HTTPS, WebSockets) | Die Steuerverbindung des Host-Agenten und die Datenträgerdaten. Nur ausgehend. |

### Instant Recovery {#instant-recovery}

| Von → nach | Port | Wofür |
|---|---|---|
| ESXi-Hosts (ihre VMkernel-Adressen) und XCP-ng-Hosts → Backup-Server | TCP und UDP 111, TCP 2049, TCP und UDP 20048 | Der NFS-Datastore oder das Storage-Repository, aus dem eine wiederhergestellte VM läuft. Nur wenn der NFS-Server eingeschaltet ist (siehe die [Konfigurationsreferenz](configuration.md#instant-recovery-and-its-nfs-server)). |

Der NFS-Server ist Teil des Backup-Servers. Unter Linux darf der NFS-Server des Kernels nicht laufen; unter Windows darf
die Rolle *Server for NFS* nicht installiert sein: Beide belegen dieselben Ports.

### Dateien wiederherstellen {#restoring-files}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → Dateiserver, Domain Controller, DFS-Namespace-Server | TCP 445 (SMB) | Dateien auf eine Netzwerkfreigabe wiederherstellen und DFS-Pfade auflösen. |
| Backup-Server → Linux-VMs | TCP 22 (SSH) | Dateien in Linux-VMs wiederherstellen. |

### Kubernetes {#kubernetes}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → Kubernetes-API-Server | TCP 6443 (HTTPS) | Inventar, Objekte, Snapshots, Mover-Pods, Hooks. Nicht nötig für Cluster, die über ihren Agenten erreicht werden. |
| Mover-Pods → Backup-Server | TCP 9555 (HTTPS) | Volume-Daten von Backups und Restores, Dateien eines Datei-Restores in einen PVC. Nur ausgehend. |
| Cluster-Agent → Backup-Server | TCP 9555 (HTTPS, WebSockets) | Für Cluster, die über ihren Agenten erreicht werden. Nur ausgehend. |
| Backup-Server → Container-Registry | HTTPS (der Port der Registry) | Das Mover-Image hochladen (Push). |
| Cluster-Nodes → Container-Registry | HTTPS (der Port der Registry) | Das Mover-Image laden (Pull). |

### Storage-Systeme, S3 und iSCSI {#storage-systems-s3-and-iscsi}

| Von → nach | Port | Wofür |
|---|---|---|
| Backup-Server → Storage-System | HTTPS (die API des Storage-Systems) | Snapshots für Backups aus Storage-Snapshots. |
| Backup-Proxy mit SAN-Zugriff → iSCSI-Adressen des Storage-Systems | TCP 3260 | Storage-Snapshots lesen. |
| Backup-Server oder der Proxy, der das Repository hält → S3-Endpunkt | HTTPS | S3-Repositories. |
| Linux-Backup-Proxy → iSCSI-Target | TCP 3260 | Repository-Datenträger auf einer LUN Ihres Speichers. |
