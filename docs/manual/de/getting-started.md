---
audience: [administrator]
group: start
order: 20
translated-from: 6d7069919917
---
# Erste Schritte

Diese Schritte führen eine neue Installation zu ihrem ersten Backup und ihrem ersten Restore. Sie brauchen die Rolle
Administrator.

1. **Installieren Sie den Server** und öffnen Sie die Konsole. Beim ersten Start fragt die Konsole nach dem Setup-Token
   und legt den ersten Administrator an. Siehe [Installation](installation.md).
2. **Legen Sie ein Repository an**, in das die Backups gehen: **Backup Infrastructure → Repositories**,
   **Add repository**. Siehe [Repositories](repositories.md).
3. **Verbinden Sie eine Quelle**: einen XCP-ng-Pool, ein vCenter oder einen Hyper-V-Host oder -Cluster unter
   **Sources → Virtualization**, einen Kubernetes-Cluster unter **Sources → Kubernetes Clusters** oder physische Computer
   unter **Sources → Computers**. Siehe [XCP-ng- und XenServer-Pools](xcp-ng-pools.md), [VMware vSphere](vsphere.md),
   [Microsoft Hyper-V](hyper-v.md), [Kubernetes-Cluster](kubernetes.md) und [Physische Computer](computers.md).
4. **Hinterlegen Sie Zugangsdaten**, wenn Backups anwendungskonsistent sein oder SQL-Server-Logs gesichert werden
   sollen: **Administration → Credentials**. Siehe [Zugangsdaten](credentials.md) und [Gast-Agenten](guest-agents.md).
   Sie können diesen Schritt überspringen und später nachholen.
5. **Legen Sie einen Backup-Job an**: **Backup Jobs**, **New job**. Siehe
   [Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job).
6. **Starten Sie den Job** mit seinem Play-Knopf und verfolgen Sie seine Session. Siehe
   [Einen Job sofort starten](backup-jobs.md#run-a-job-now) und [History und Sessions](history.md).
7. **Testen Sie einen Restore**: Stellen Sie unter **Backups & Restore** ein paar Dateien oder eine ganze VM als neue VM
   wieder her. Ein Backup, das Sie nie wiederhergestellt haben, ist nicht bewiesen. Siehe [Restore](restore.md).
8. **Legen Sie Benutzer an** und geben Sie ihnen Rollen, oder binden Sie Active Directory oder einen Identity Provider
   an: **Administration → Users & Roles**. Siehe [Benutzer, Rollen und Anmeldung](users-and-roles.md).
9. **Sichern Sie den Schlüsselbund des Servers.** Er schützt die gespeicherten Passwörter; ohne ihn müssen Sie nach
   dem Verlust des Servers jedes Passwort neu eingeben. Siehe [Der Backup-Server selbst](server.md).

Danach laufen die Jobs nach ihren Zeitplänen. **Home** zeigt, was Aufmerksamkeit braucht.
