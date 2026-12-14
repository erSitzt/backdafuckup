---
routes: [/inventory]
manual: inventory#the-vm-list
translated-from: 255aca5dc47f
---
# Inventory

Die VMs, Hosts, Speicher und Netzwerke der Pools, vCenter und Hyper-V-Hosts und -Cluster und ob jede VM ein Backup
hat.

## Alle {#everyone}
- **Without backup** zeigt die VMs, die kein Job sichert und die keinen Restore-Point haben.
- **Newest backup** zeigt das Alter des neuesten Restore-Points jeder VM; wählen Sie es, um die VM in
  **Backups & Restore** zu öffnen.
- **CBT** zeigt, ob Changed Block Tracking für die VM eingeschaltet ist.
- **Search by name, host or guest OS** schränkt jeden Pool ein. Die Reiter **Storage**, **Networks** und **Hosts**
  zeigen den Rest jedes Pools.
