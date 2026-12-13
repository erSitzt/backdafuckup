---
routes: [/infrastructure/pools]
manual: xcp-ng-pools#add-an-xcp-ng-pool
translated-from: b585dd2def2f
---
# Virtualization

Die XCP-ng-/XenServer-Pools, VMware-vCenter und Hyper-V-Hosts und -Cluster, deren VMs gesichert werden. Klappen Sie
einen Eintrag auf, um seine vertrauenswürdigen Zertifikate zu sehen.

## Alle {#everyone}
- Ein Pool oder vCenter, der nicht erreichbar ist, zeigt den Grund, wenn Sie ihn aufklappen.
- **Sources → Inventory** zeigt die VMs, Speicher und Netzwerke von jedem; sein Reiter **Networks** zeigt, welches
  Pool-Netzwerk den Zweck NBD hat.

## Operator {#operator}
- **Rescan** liest die VMs, Hosts, Speicher und Netzwerke neu, zum Beispiel nachdem Sie VMs angelegt haben.

## Administrator {#administrator}
- **Add pool, vCenter or Hyper-V** verbindet einen Pool (die Adresse eines beliebigen Hosts), ein vCenter oder einen
  Hyper-V-Host oder -Cluster. Prüfen Sie das Zertifikat eines Pools oder vCenters, bevor Sie **Trust certificate**
  wählen.
- Hyper-V: Der Server installiert den Host-Agenten auf jedem Host mit einem Windows-Administratorkonto. Nachdem ein
  Knoten dem Cluster beigetreten ist, wählen Sie **Install host agents**.
- Backups eines Pools lesen die Datenträger über NBD: Geben Sie einem Pool-Netzwerk den Zweck NBD.
- vCenter-Backups brauchen eine Backup-Proxy-VM unter **Backup Infrastructure → Backup Proxies**.
- **Change account** nach einer Passwortänderung: Der Server meldet sich zuerst damit an; Jobs und Restore-Points
  bleiben.
- **Remove** behält die Restore-Points. Ein Pool oder vCenter, den Jobs noch nutzen, lässt sich nicht entfernen.
