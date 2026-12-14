---
audience: [administrator]
group: back-up
order: 13
translated-from: 309cbe40ef58
---
# Microsoft Hyper-V

backdafuckup sichert die VMs einzelner Hyper-V-Hosts und von Failover-Clustern und stellt VMs dort wieder her. Auf jedem
Host erstellt ein [Host-Agent](glossary.md#host-agent) die Checkpoints und liest und schreibt dort die virtuellen
Datenträger. Der Backup-Server braucht keine Microsoft-Software.

Sie brauchen die Rolle Administrator und:
- Hyper-V-Hosts mit Windows Server 2016 oder neuer. Ein Failover-Cluster zählt als eine Verbindung; seine VMs werden auf
  dem Knoten gesichert, dem sie gerade gehören.
- Ein Windows-Konto, das auf jedem Host Administrator ist, lokal oder in der Domäne, gespeichert unter
  **Administration → Credentials** (siehe [Konten und Berechtigungen](permissions.md#hyper-v-hosts)). Der Server
  installiert damit die Host-Agenten über SMB: Port 445 und die Freigabe C$ jedes Hosts müssen für den Backup-Server
  offen sein. Ohne Konto installieren Sie die Host-Agenten selbst, siehe [Host-Agenten](#host-agents).
- Die Server-Adresse für Agenten, festgelegt unter **Backup Infrastructure → Guest Agents** (siehe
  [Die Server-Adresse festlegen](guest-agents.md#set-the-server-address)). Die Host-Agenten verbinden sich mit ihr.
- Einen Netzwerkweg von jedem Host zum Backup-Server. Die Ports stehen unter
  [Voraussetzungen und Netzwerk-Ports](requirements.md).
- Für anwendungskonsistente Backups ohne den backdafuckup-Agent: den Hyper-V-Integrationsdienst **Backup (volume
  shadow copy)** in den Gästen.

## Einen Hyper-V-Host oder -Cluster hinzufügen {#add-a-hyper-v-host-or-cluster}

1. Öffnen Sie **Sources → Virtualization** und wählen Sie **Add pool, vCenter or Hyper-V**.
2. Wählen Sie **Microsoft Hyper-V**.
3. Geben Sie den DNS-Namen des Hosts oder des Failover-Clusters ein, zum Beispiel `hv-cluster01.example.com`.
4. Wählen Sie **Next**.
5. Prüfen Sie den **Display name**; der Name ist vorgeschlagen.
6. Wählen Sie den **Windows administrator of the hosts**.
7. Wählen Sie **Connect and add**.

Der Server installiert den Host-Agent auf dem Host, oder auf dem Knoten, der für den Clusternamen antwortet, und danach
auf jedem anderen Knoten, und wartet, bis jeder Agent verbunden ist. Dann fügt er die Verbindung hinzu. Hosts, deren
Agent verbunden ist, bleiben unverändert. Während der Installation zeigt der Dialog den Host, an dem er arbeitet, und
verweist auf die Session mit den Einzelheiten.

Ohne Konto fügt der Dialog den Host oder Cluster nur hinzu, wenn seine Host-Agenten schon verbunden sind. Ein Cluster wird
nur hinzugefügt, wenn jeder Knoten einen hat; die Meldung nennt die Knoten ohne.

Die VMs des Hosts oder Clusters stehen danach unter **Sources → Inventory**, mit ihrem Knoten und ob ihre Datenträger
[RCT](glossary.md#rct) haben. VMs mit einer Konfigurationsversion unter 6.2 (unter Windows Server 2012 R2 erstellt und
nicht aktualisiert) haben keins: Jedes Backup liest ihre Datenträger vollständig. **Upgrade Configuration Version** im
Hyper-V-Manager, bei ausgeschalteter VM, gibt ihnen RCT.

![Das Inventory mit einem Hyper-V-Failovercluster: seine VMs mit Betriebszustand, Knoten, Größe, RCT und ihrem neuesten Backup](images/hyperv-inventory.png)

**Rescan** und **Remove** funktionieren wie bei einem Pool: siehe [Einen Pool neu scannen](xcp-ng-pools.md#rescan-a-pool)
und [Einen Pool entfernen](xcp-ng-pools.md#remove-a-pool).

## Host-Agenten {#host-agents}

Der Host-Agent ist der backdafuckup-Proxy-Agent für Windows und läuft auf dem Host als Dienst `backdafuckup-proxy`. Er
verbindet sich selbst mit dem Backup-Server und steht unter **Backup Infrastructure → Backup Proxies**, benannt nach dem
Host. Er erstellt und entfernt die Checkpoints, liest die Datenträger für Backups und schreibt sie für Restores. Er
aktualisiert sich selbst vom Server und ändert keine Einstellung des Hosts. Nur wenn das Hyper-V- oder
Failovercluster-Modul für Windows PowerShell fehlt, fügt er dieses Windows-Feature hinzu, ohne Neustart, und schreibt
das in sein Log. Mehr unter [Host-Agenten auf Hyper-V-Hosts](proxies.md#host-agents-on-hyper-v-hosts). Der Reiter
**Hosts** der Verbindung unter **Sources → Inventory** zeigt den Host-Agent jedes Knotens:

![Die Knoten eines Hyper-V-Failoverclusters im Inventory: Adresse, Cluster, Windows-Version, Host-Agent und die Zahl der VMs](images/hyperv-nodes.png)

Wenn ein Knoten dem Cluster beitritt, installieren Sie den Agent dort:

1. Öffnen Sie **Sources → Virtualization** und klappen Sie die Hyper-V-Verbindung auf.
2. Wählen Sie **Install host agents**, wählen Sie den **Windows administrator of the hosts** und wählen Sie **Install**.

![Ein Hyper-V-Cluster aufgeklappt unter Virtualization: Install host agents ist geöffnet, der Windows-Administrator der Hosts ist gewählt](images/hyperv-cluster.png)

Die Session zeigt jeden Host, auf dem sie installiert. Um den Agent stattdessen von Hand zu installieren, fügen Sie auf
dem Host einen Windows-Proxy hinzu, wie in [Einen Windows-Proxy hinzufügen](proxies.md#add-a-windows-proxy) beschrieben.
Dieses Installationsskript braucht `curl.exe`, das Windows Server 2016 nicht hat: Lassen Sie auf solchen Hosts den
Server den Agent installieren.

## Was ein Hyper-V-Backup tut {#what-a-hyper-v-backup-does}

- Der Job erstellt einen [Recovery-Checkpoint](glossary.md#recovery-checkpoint) der VM, benannt mit `backdafuckup` und
  der Id des Restore-Points. Checkpoints, die Sie selbst gemacht haben, werden nie angefasst. Der Arbeitsspeicher der VM
  wird nicht gesichert.
- Mit eingeschalteter Gastverarbeitung ist der Checkpoint anwendungskonsistent: Der backdafuckup-Agent in der VM führt
  VSS aus, mit SQL Server und Active Directory wie bei den anderen Plattformen (siehe [Gast-Agenten](guest-agents.md)),
  oder ohne den Agent führt der Hyper-V-Backup-Integrationsdienst VSS im Gast aus. Kann Hyper-V den Gast nicht
  stilllegen, wird der Checkpoint absturzkonsistent erstellt, mit einer Warnung. Ohne Gastverarbeitung ist er
  absturzkonsistent.
- Auch eine ausgeschaltete VM bekommt einen Checkpoint, ohne einen Gast zu fragen: Ihre Datenträger ruhen.
- Nachdem die Datenträger gelesen sind, wird der Checkpoint zu einem [Referenzpunkt](glossary.md#reference-point):
  Hyper-V führt seine Dateien zurück, und das nächste Backup fragt Resilient Change Tracking ([RCT](glossary.md#rct)),
  welche Blöcke sich seitdem geändert haben. Das erste Backup liest nur die belegten Bereiche jedes Datenträgers, die
  folgenden nur die geänderten Blöcke. Eine VM behält nur den Referenzpunkt ihres neuesten Backups.
- Wenn ein Datenträger gewachsen ist oder sein Referenzpunkt fehlt, liest das nächste Backup die belegten Bereiche
  erneut, mit einer Warnung, die den Grund nennt.
- Pass-through-Datenträger bleiben außen vor, mit einer Warnung: Hyper-V nimmt sie nicht in einen Checkpoint auf.
- Bei einer VM der Generation 2 sichert der Job die [Gastzustandsdatei](glossary.md#guest-state-file) des Checkpoints
  mit den UEFI-Variablen und dem vTPM, bei einer VM mit vTPM auch die Konfiguration des Checkpoints. Lassen sie sich
  nicht lesen, warnt der Lauf; die Datenträger werden trotzdem gesichert.
- Eine VM im Cluster wird auf dem Knoten gesichert, dem sie in dem Moment gehört. Nach einer Livemigration setzt das
  Backup mit den geänderten Blöcken fort.
- Nach einem Absturz oder Neustart des Backup-Servers entfernt das Aufräumen einen Checkpoint, den ein unterbrochenes
  Backup hinterlassen hat, sobald die Host-Agenten wieder verbunden sind. Backups dazwischen laufen inkrementell
  weiter.

In der Session eines Backups zeigt der Datenpfad den Host-Agent jedes Knotens, der Datenträger gelesen hat:

![Eine Hyper-V-Backup-Session: der Host-Agent auf jedem Knoten liest die VHDX-Dateien vom Cluster Shared Volume und sendet die Daten an den Backup-Server, der sie in das Repository schreibt](images/hyperv-session.png)

Die Einstellungen eines Jobs stehen unter [Backup-Jobs](backup-jobs.md).

## Restores nach Hyper-V {#restores-into-hyper-v}

Eine ganze VM wird an ihrem ursprünglichen Ort oder als neue VM auf einem Host Ihrer Wahl wiederhergestellt, auf ein
Cluster Shared Volume oder eines der eigenen Volumes des Hosts; jeder Netzwerkadapter wird mit einem virtuellen Switch
Ihrer Wahl verbunden. Die Datenträger werden dynamische VHDX-Dateien in einem Ordner mit dem Namen der VM. Eine VM,
deren Datenträger alle auf Cluster Shared Volumes liegen, wird eine hochverfügbare Rolle des Clusters.

![Der Restore-Assistent für eine Hyper-V-VM im Schritt Target: der Cluster, der Name der neuen VM, der Host und je Datenträger das Cluster Shared Volume oder ein eigenes Volume eines Knotens](images/hyperv-restore.png)

Am ursprünglichen Ort wird die vorhandene VM heruntergefahren und mit `(replaced` und dem Datum umbenannt, oder mit
ihren Dateien gelöscht, wenn Sie das wählen. Die wiederhergestellte VM behält die BIOS-GUID und die MAC-Adressen des
Originals. Ein fehlgeschlagener Restore entfernt, was er angelegt hat, und gibt dem Original seinen Namen zurück.

Jede wiederhergestellte VM, auch eine neue, behält die Geräte-IDs ihrer Netzwerkadapter. So behält der Gast deren
Einstellungen, etwa eine statische IP-Adresse (siehe
[Was ein Hyper-V-Restore auslässt](restore-vm.md#what-a-hyper-v-restore-leaves-out)).

Ein Restore schreibt die gesicherte Gastzustandsdatei vor dem ersten Start in die neue VM, sodass die UEFI-Variablen
zurückkommen. Ein vTPM behält seinen Inhalt auf Hosts, die den Key-Protector-Guardian des Originals haben; anderswo
bekommt die VM einen neuen, leeren vTPM, mit einer Warnung. Auf einem Host älter als Windows Server 2025 kann eine VM
ohne eigene UEFI-Variablen mit Secure Boot aus angelegt werden. Siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm).

Was ein Hyper-V-Restore auslässt, etwa Pass-through-Datenträger, steht in
[Eine ganze VM wiederherstellen](restore-vm.md#what-a-hyper-v-restore-leaves-out).

Wie Sie wiederherstellen: [Eine ganze VM wiederherstellen](restore-vm.md),
[Schnelles Zurücksetzen unter Hyper-V](restore-vm.md#quick-rollback-on-hyper-v) und [Dateien und Ordner](file-restore.md).

[Instant Recovery](instant-recovery.md) startet eine Hyper-V-VM oder einen Computer innerhalb von Minuten von
Pass-through-Datenträgern, die der Host-Agent vom Backup-Server bereitstellt. Was sie schreibt, geht in Overlays auf
einem Cluster Shared Volume oder einem Volume des Hosts. **Migrate** kopiert die Datenträger später in VHDX-Dateien und
startet die VM einmal von ihnen neu.
