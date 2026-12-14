---
audience: [administrator]
group: reference
order: 30
translated-from: f3a904216022
---
# Konten und Berechtigungen

Der Backup-Server arbeitet mit Konten anderer Systeme: der Hypervisoren, der Cluster, der Gäste, des Speichers und der
Verzeichnisdienste. Dieses Kapitel sagt, welche Rechte jedes Konto braucht. Es richtet sich an Administratoren, die diese
Konten vorbereiten.

Geben Sie jedem Konto nur die hier genannten Rechte und verwenden Sie ein eigenes Konto für backdafuckup, damit seine
Aktionen in den Logs des anderen Systems leicht zu finden sind.

## Überblick {#overview}

| Konto | Wofür | Wo Sie es eingeben | Rechte |
|---|---|---|---|
| Konto des XCP-ng- oder XenServer-Pools | Backups und Restores der VMs des Pools | Wenn Sie den Pool unter **Sources → Virtualization** hinzufügen | [Pool Admin oder Pool Operator](#xcp-ng-and-xenserver-pools) |
| vCenter-Benutzer | Backups und Restores von vSphere-VMs, Instant Recovery | Wenn Sie das vCenter unter **Sources → Virtualization** hinzufügen | [Eine Rolle mit den aufgeführten Rechten](#vcenter-account) |
| Windows-Administrator der Hyper-V-Hosts | Installation der Host-Agenten auf Hyper-V-Hosts und Clusterknoten | Wenn Sie den Host oder Cluster unter **Sources → Virtualization** hinzufügen, und mit **Install host agents** dort; gespeichert unter **Administration → Credentials** | [Administrator auf jedem Host](#hyper-v-hosts) |
| Kubernetes-ServiceAccount | Backups und Restores von Namespaces | Angelegt vom Setup-Manifest unter **Sources → Kubernetes Clusters** | [Die Rollen des Setup-Manifests](#kubernetes-clusters) |
| Windows-Administrator | Push-Installation des Gast-Agenten | **Administration → Credentials** | [Lokaler Administrator im Gast](#windows-accounts-for-the-guest-agent) |
| SQL-Server-Konto | SQL-Server-Snapshot, Log-Backups, Restores, Bereitstellen | **Administration → Credentials** | [sysadmin oder dbcreator](#sql-server-accounts) |
| Domänenadministrator | Active-Directory-Backups öffnen und wiederherstellen | **Administration → Credentials** | [Domain Admins oder Enterprise Admins](#active-directory-accounts) |
| Windows-Konto mit Schreibzugriff | Dateien auf eine Netzwerkfreigabe wiederherstellen | **Administration → Credentials** | Schreibzugriff auf den Zielordner |
| Linux-Konto | Dateien über SSH in Linux-VMs wiederherstellen | **Administration → Credentials** | `root` oder ein Konto, das `sudo` verwenden darf |
| Lookup-Konto | Verzeichnisbenutzer, die sich über Active Directory anmelden, erneut prüfen | **Administration → Credentials**, dann **Administration → Settings** | Benutzer und Gruppen im Verzeichnis lesen |
| Benutzer des Storage-Systems | Backups aus Storage-Snapshots | **Storage Hardware → Storage Systems** | [Die Rolle edit in der Domain der Volumes](#storage-systems) |
| S3-Access-Key | S3-Repositories | **Backup Infrastructure → Repositories** | [Objekte im Ordner des Repositorys](#s3-repositories) |
| Registry-Benutzer | Das Mover-Image für Kubernetes hochladen (Push) | **Sources → Kubernetes Clusters**, **Mover image** | Push in das Repository des Images; auf Wunsch ein Benutzer nur mit Leserecht zum Laden (Pull) |

Passwörter und Schlüssel werden mit dem Schlüsselbund des Servers verschlüsselt gespeichert und nie wieder angezeigt.

## XCP-ng- und XenServer-Pools {#xcp-ng-and-xenserver-pools}

Das Verbindungskonto legt Snapshots an und löscht sie, schaltet Changed Block Tracking ein, liest Datenträger über NBD
oder den HTTP-Export, legt Datenträger an und importiert VMs.

- Geben Sie ihm bei rollenbasiertem Zugriff *Pool Admin* (am einfachsten) oder *Pool Operator*.
- Den Zweck NBD eines Pool-Netzwerks einzuschalten braucht Pool Admin. Sie tun es einmal, auf einem Host (siehe
  [XCP-ng- und XenServer-Pools](xcp-ng-pools.md)).

## vCenter-Konto {#vcenter-account}

Legen Sie eine Rolle mit diesen Rechten an und weisen Sie sie dem Backup-Konto auf dem vCenter zu, mit Weitergabe. Oder
weisen Sie sie auf den Datacentern, Ordnern, Ressourcenpools und Datastores zu, die die Backups nutzen, die
Backup-Proxy-VMs eingeschlossen.

| Bereich | Rechte |
|---|---|
| Datastore | Browse datastore · Low level file operations · Allocate space |
| Host → Configuration | Storage partition configuration (Instant Recovery: seinen NFS-Datastore ein- und aushängen) |
| Network | Assign network (Restore) |
| Resource | Assign virtual machine to resource pool (Restore) · Migrate powered on virtual machine · Migrate powered off virtual machine (Instant Recovery: auf den Produktionsspeicher migrieren) |
| Virtual machine → Change Configuration | Add existing disk · Add new disk · Remove disk · Toggle disk change tracking · Modify device settings · Advanced configuration · Rename (Restore an den ursprünglichen Ort) |
| Virtual machine → Edit Inventory | Create new · Remove (Restore und sein Aufräumen, wenn er fehlschlägt) · Unregister (Instant Recovery: beenden) |
| Virtual machine → Guest operations | Guest operation program execution · Guest operation modifications · Guest operation queries (Installation des Agenten über VMware Tools) |
| Virtual machine → Interaction | Power on · Power off · Guest operating system management (Herunterfahren für Restores) |
| Virtual machine → Snapshot management | Create snapshot · Remove snapshot · Revert to snapshot (schnelles Zurückrollen) |

Das Konto ist ein Single-Sign-on-Benutzer des vCenters, in dessen Single-Sign-on-Domain. Ein einzelner ESXi-Host kann
nicht hinzugefügt werden.

Backups von UEFI-VMs lesen die NVRAM-Datei der VM mit ihren UEFI-Variablen, bei einem verschlüsselten VM-Verzeichnis
auch ihre Konfigurationsdatei, über HTTPS (TCP 443) vom ESXi-Host der VM. Restores schreiben sie auf demselben Weg. Die
Datastore-Rechte oben decken das ab.

### VMs mit vTPM {#vms-with-a-vtpm}

Unter vSphere braucht ein vTPM ein verschlüsseltes VM-Verzeichnis. Um eine solche VM mit ihrem vTPM wiederherzustellen,
braucht die Rolle zusätzlich diese Rechte, auf den VM-Ordnern und den VMs, die die Restores anlegen:

| Bereich | Rechte |
|---|---|
| Cryptographic operations | Register VM · Encrypt |
| Virtual machine → Edit Inventory | Register · Unregister |
| Virtual machine → Change Configuration | Add or remove device |

- **Register VM** bringt die VM mit ihrem ursprünglichen Schlüssel zurück, sodass der vTPM seinen Inhalt behält: Der
  Restore entfernt die neue VM aus dem Inventar und registriert sie mit diesem Schlüssel neu. Er prüft Register VM,
  Register und Unregister zuerst auf dem VM-Ordner; fehlt eines davon, bekommt die VM einen neuen vTPM wie unten.
- **Encrypt** gibt der VM einen neuen, leeren vTPM und verschlüsselt ihr VM-Verzeichnis, wenn der ursprüngliche
  Schlüssel nicht nutzbar ist. Ohne das Recht warnt der Restore und legt keinen vTPM an; die VM bleibt unverschlüsselt.

Das Session-Log nennt ein fehlendes Recht mit seiner ID, etwa `Cryptographer.RegisterVM` oder `Cryptographer.Encrypt`.
Siehe [Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

### Verwaltete Proxy-VMs {#managed-proxy-vms}

Für [verwaltete Proxy-VMs](vsphere.md#managed-proxy-vms) braucht die Rolle zusätzlich diese Rechte, auf dem VM-Ordner,
dem Ressourcenpool, dem Datastore und der Portgruppe jedes Clusters, in den die Proxy-VMs kommen. **Test** in den
Einstellungen der verwalteten Proxys des vCenters nennt fehlende.

| Bereich | Rechte |
|---|---|
| Datastore | Allocate space · Browse datastore · Low level file operations |
| Network | Assign network |
| Resource | Assign virtual machine to resource pool |
| Virtual machine → Change Configuration | Add existing disk · Add or remove device · Modify device settings · Extend virtual disk · Advanced configuration · Change CPU count · Change Memory · Set annotation |
| Virtual machine → Edit Inventory | Create new · Create from existing · Remove |
| Virtual machine → Interaction | Power on · Power off · Configure CD media |
| Virtual machine → Provisioning | Clone virtual machine · Deploy template · Mark as template |

## Hyper-V-Hosts {#hyper-v-hosts}

Das Windows-Konto einer [Hyper-V-Verbindung](hyper-v.md) dient nur zur Installation der Host-Agenten: wenn Sie den Host
oder Cluster hinzufügen und wenn Sie unter **Sources → Virtualization** **Install host agents** wählen. Es meldet sich
über SMB (TCP 445) an, kopiert den Agenten auf die Freigabe `C$` jedes Hosts und legt dort seinen Dienst an und startet
ihn. Die Verbindung behält es nicht: Sie wählen es für jede Installation erneut.

Es muss auf jedem Host der Verbindung Administrator sein, in einem Cluster auf jedem Knoten.

- **Ein Domänenkonto** in der lokalen Gruppe Administratoren der Hosts funktioniert direkt: `CORP\backup-install` oder
  `backup-install@corp.example`.
- **Ein lokales Konto:** Wie beim Gast-Agenten funktioniert nur der eingebaute `.\Administrator` ohne Änderungen; andere
  lokale Konten brauchen `LocalAccountTokenFilterPolicy=1` (siehe
  [Windows-Konten für den Gast-Agenten](#windows-accounts-for-the-guest-agent)). In einem Arbeitsgruppen-Cluster
  verwenden Sie ein Konto mit demselben Namen und Kennwort auf jedem Knoten.
- Das Konto meldet sich mit NTLM an. Wenn NTLM auf den Hosts per Richtlinie gesperrt ist, installieren Sie die
  Host-Agenten von Hand.

Der Host-Agent läuft als lokales Systemkonto des Hosts. Er braucht kein eigenes Konto: Er arbeitet über die
Schnittstellen von Hyper-V und Failovercluster des Hosts und verbindet sich mit dem Schlüssel, den er bei seiner
Registrierung bekommen hat, zum Backup-Server. Ohne das Konto installieren Sie die Host-Agenten von Hand (siehe
[Host-Agenten](hyper-v.md#host-agents)).

## Kubernetes-Cluster {#kubernetes-clusters}

Der Server arbeitet in einem Cluster mit einem ServiceAccount, den das Setup-Manifest anlegt. Holen Sie das Manifest
unter **Sources → Kubernetes Clusters**, **Setup manifest**, und wenden Sie es mit
`kubectl apply -f backdafuckup-setup.yaml` an. Schalten Sie **With the restore role** für einen Cluster aus, der nur
gesichert wird; schalten Sie **With the node agent** ein, um Pod-Volumes und CSI-Volumes ohne Snapshots zu lesen.

| Objekt | Was es darf |
|---|---|
| Namespace `backdafuckup-system`, mit dem Pod-Security-Level `baseline` | Der Arbeits-Namespace: temporäre PVCs und die Mover-Pods. |
| ServiceAccount `backdafuckup` und sein Token-Secret `backdafuckup-token` | Das Konto, das der Server verwendet. |
| ClusterRole `backdafuckup-backup` | Jedes Objekt auflisten und beobachten (list, watch), Secrets eingeschlossen; `get` nur auf die Arten, die es über den Namen liest (Core-Objekte, Workloads, CRDs, StorageClasses, Snapshots), nie auf alles, was die API des Kubelets einschließen würde. VolumeSnapshots und VolumeSnapshotContents anlegen und löschen. `get` und `create` auf `pods/exec`, für Hooks und den Node-Agenten. PersistentVolumes, für die schreibgeschützten Kopien von Volumes, die Datei für Datei gelesen werden. |
| Role `backdafuckup-work` in `backdafuckup-system` | PVCs, Pods und Secrets des Arbeits-Namespaces; das Image des Deployments `backdafuckup-agent` des Cluster-Agenten ändern. |
| ClusterRole `backdafuckup-restore` (optional, **With the restore role**) | Objekte in jedem Namespace anlegen, ändern und löschen, für Restores und für den Mover-Pod eines Datei-Restores. `bind` und `escalate` auf Roles und ClusterRoles, um RoleBindings und die ClusterRoles eines ganzen Clusters wiederherzustellen. Zusammen ist das so viel wie cluster-admin. |
| Namespace `backdafuckup-node` mit seinem DaemonSet (optional, **With the node agent**) | Der Node-Agent: ein Pod je Node, auf dem Pod-Security-Level `privileged`, den er für sein schreibgeschütztes Einhängen des Kubelet-Verzeichnisses braucht. |
| ServiceAccount, ClusterRole und Binding `backdafuckup-node` (mit dem Node-Agenten) | Nur `get` auf `nodes/stats`: die Statistiken der Kubelets. |
| Role und RoleBinding `backdafuckup-node-update` (mit dem Node-Agenten) | Das Konto des Servers darf das Image des DaemonSets `backdafuckup-node` ändern, sonst nichts dort. |

Ein Cluster, der über seinen Agenten erreicht wird, bekommt dieselben Rollen, dazu das Deployment des Agenten und ein
Secret mit seinem Verbindungs-Token. Bewahren Sie dieses Manifest wie ein Passwort auf. Unter OpenShift braucht der
ServiceAccount außerdem eine Security Context Constraint, die die Mover-Pods als root laufen lässt (zum Beispiel
`anyuid`); das Manifest legt sie nicht an.

Wenn die Konsole ein fehlendes Recht meldet, wenden Sie das aktuelle Setup-Manifest erneut an. Siehe
[Kubernetes-Cluster](kubernetes.md).

## Windows-Konten für den Gast-Agenten {#windows-accounts-for-the-guest-agent}

Die Push-Installation kopiert den Agenten über SMB auf die VM oder den Computer und legt dort einen Dienst an.

- **Ein Domänenkonto** in der lokalen Gruppe Administratoren funktioniert direkt: `CORP\backup-install` oder
  `backup-install@corp.example`.
- **Ein lokales Konto:** Windows filtert Netzwerkanmeldungen lokaler Administratoren (Benutzerkontensteuerung). Nur der
  eingebaute `.\Administrator` funktioniert ohne Änderungen; andere lokale Konten brauchen
  `LocalAccountTokenFilterPolicy=1`, was die Benutzerkontensteuerung schwächt.
- Wenn NTLM per Richtlinie gesperrt ist, installieren Sie den Agenten stattdessen mit dem Setup-Paket (**Backup
  Infrastructure → Guest Agents**, **Download setup**).

Unter vSphere braucht bei eingeschalteter Benutzerkontensteuerung auch die Installation über VMware Tools den
eingebauten Administrator oder ein Domänenkonto in der lokalen Gruppe Administratoren. Siehe
[Gast-Agenten](guest-agents.md).

## SQL-Server-Konten {#sql-server-accounts}

Ein Windows-Konto (der Agent meldet sich damit im Gast an; `.\name` für ein lokales Konto) oder ein SQL-Server-Login.
Der Agent speichert es nie.

| Aufgabe | Rechte auf der Instanz |
|---|---|
| Gastverarbeitung mit der Methode SQL-Server-Snapshot | `sysadmin` |
| SQL-Server-Log- und -Vollbackups | `sysadmin` |
| Eine Datenbank bereitstellen, als neue Datenbank wiederherstellen | `dbcreator` oder `sysadmin` |
| Die ursprüngliche Datenbank überschreiben, eine .bak exportieren | `sysadmin` |

Nur mit `dbcreator` hängt das Konto eine Datenbank an, kann sie danach aber nicht öffnen; ein `sysadmin` kann ihm die
Datenbank geben. Der Dialog und das Session-Log sagen das. Siehe [SQL-Server-Datenbanken](sql-server.md).

## Active-Directory-Konten {#active-directory-accounts}

- **Verzeichnis-Backups öffnen und wiederherstellen:** ein Mitglied von Domain Admins oder Enterprise Admins der Domäne.
  Das geöffnete Backup wird nur ihm bereitgestellt, und ein Restore schreibt als dieses Konto, sodass die eigenen
  Berechtigungen und die Überwachung der Domäne gelten. Siehe [Active Directory](active-directory.md).
- **Lookup-Konto für die Anmeldung:** Zugangsdaten eines Windows-Kontos, das Benutzer und Gruppen lesen darf. Siehe
  [Anmeldung über Active Directory](users-and-roles.md#sign-in-through-active-directory).

## Storage-Systeme {#storage-systems}

Für Backups aus Storage-Snapshots auf HPE Alletra MP: ein Benutzer der API des Storage-Systems mit der Rolle *edit* in
einer Domain, die die Volumes enthält. Weitere Rechte sind nicht nötig. Das Storage-System braucht die Lizenz Virtual
Copy. Mit einem Benutzer, der nur lesen darf (browse), zeigt die Konsole die Befehle zum Anlegen der Host-Objekte, die
ein Array-Administrator ausführt. Siehe [Storage-Systeme](storage-systems.md).

## S3-Repositories {#s3-repositories}

Der Access-Key muss Objekte im Ordner des Repositorys auflisten, lesen, schreiben und löschen und Multipart-Uploads
abbrechen dürfen. Der Bucket muss existieren: backdafuckup legt nie einen Bucket an oder löscht ihn und berührt nur
Objekte unterhalb seines Ordners. Siehe [S3-Repositories](s3-repositories.md).
