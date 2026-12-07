---
audience: [everyone]
group: back-up
order: 70
translated-from: 356b748646f3
---
# Inventory

**Sources → Inventory** zeigt die VMs, Hosts, Speicher und Netzwerke jedes XCP-ng-Pools und vCenters, wie diese sie
melden, und ob jede VM ein Backup hat. Nutzen Sie es, um VMs zu finden, die kein Job sichert. Jeder Benutzer mit einer
globalen Rolle kann es öffnen, ab Read-only aufwärts; Änderungen geschehen anderswo.

Das Inventory listet nur VMs von Pools und vCentern. Kubernetes-Namespaces stehen unter
**Sources → Kubernetes Clusters** (siehe [Kubernetes-Cluster](kubernetes.md)), physische Computer unter
**Sources → Computers**. Wenn noch kein Pool oder vCenter hinzugefügt ist, fügen Sie zuerst einen unter
**Sources → Virtualization** hinzu.

## Die VM-Liste {#the-vm-list}

Jeder Pool und jedes vCenter ist ein eigenes Panel. Sein Kopf zeigt, wie viele VMs es hat, wie viele laufen, wie viele
ein Backup haben und wie viele Hosts. Der Reiter **VMs** listet seine VMs:

![Das Inventory: die VMs des Pools mit Betriebszustand, Host, Größe, Änderungsverfolgung und ihrem neuesten Backup](images/inventory.png)

| Spalte | Was sie zeigt |
|---|---|
| **Name** | Der Name der VM, darunter ihr Gastbetriebssystem (vSphere) oder ihre Beschreibung (XCP-ng). |
| **Power** | Running, Off, Suspended oder Paused. |
| **Host** | Der Host, auf dem die VM läuft. Zeigen Sie mit der Maus darauf, um den vollen Namen zu sehen. |
| **vCPU**, **Memory**, **Disks** | Die Größe der VM: virtuelle CPUs, Arbeitsspeicher und die Größe und Zahl ihrer Datenträger. |
| **CBT** | Ein Haken, wenn die [Änderungsverfolgung](glossary.md#cbt) an ist, sodass inkrementelle Backups nur lesen, was sich geändert hat. Ein Strich, wenn sie aus ist; ein Job schaltet sie mit seinem ersten Backup ein. |
| **Newest backup** | Wie alt der neueste Restore-Point der VM ist, und die Jobs, die sie sichern. **no restore point** bedeutet, dass ein Job die VM enthält, sie aber noch nicht gesichert hat. **none** bedeutet, dass kein Job sie sichert und es keinen Restore-Point gibt. |

Wählen Sie einen Spaltenkopf, um danach zu sortieren. Wählen Sie das Alter unter **Newest backup**, um die
Restore-Points der VM in **Backups & Restore** zu öffnen.

Auf einem schmalen Bildschirm sind die weniger wichtigen Spalten ausgeblendet.

## VMs ohne Backup finden {#find-vms-without-a-backup}

1. Öffnen Sie **Sources → Inventory**.
2. Wählen Sie **Without backup**. Jedes Panel listet jetzt nur die VMs, die kein Job sichert und die keinen
   Restore-Point haben.
3. Nehmen Sie die VMs, die Sie schützen möchten, in einen Backup-Job auf (siehe [Backup-Jobs](backup-jobs.md)).

**Running** listet nur VMs, die laufen, und **All VMs** listet wieder jede VM. **Search by name, host or guest OS**
schränkt die Liste weiter ein. Der Name des Reiters sagt, wie viele VMs er zeigt, zum Beispiel „VMs (3 of 42)“.

Auf **Home** zählt die Karte **Key figures** unter **Protected VMs**, wie viele VMs noch keinen Restore-Point haben; ihr
Link **show** öffnet diese Seite.

## Speicher, Netzwerke und Hosts {#storage-networks-and-hosts}

Jedes Panel hat drei weitere Reiter. Die Suche schränkt sie nach Namen ein.

- **Storage:** die Storage-Repositories oder Datastores mit ihrem Typ, wie voll sie sind und ihrer Größe. Gemeinsamer
  Speicher ist mit **shared** markiert.
- **Networks:** die Netzwerke des Pools. Für XCP-ng mit ihrer **Bridge**, ihrer **MTU** und ob
  [NBD](glossary.md#nbd) auf ihnen aktiviert ist (**NBD**: `tls` oder `insecure`); für vSphere mit ihrem **Type**
  (Standardnetzwerk, verteilte Portgruppe, NSX-Netzwerk). Wie Sie NBD in einem Pool-Netzwerk aktivieren, steht in
  [XCP-ng- und XenServer-Pools](xcp-ng-pools.md).
- **Hosts:** jeder Host mit seiner **Address** und der Zahl seiner **VMs**; für vSphere außerdem sein **Cluster**,
  seine **Version** und sein **State** (zum Beispiel Wartung).
