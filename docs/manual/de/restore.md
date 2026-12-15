---
audience: [restore-operator, sql-publisher]
group: restore
order: 10
translated-from: 2f9218d5b514
---
# Restore

Sie stellen aus einem [Restore-Point](glossary.md#restore-point) wieder her: dem Zustand einer VM, eines Computers oder
eines Kubernetes-Namespaces zum Zeitpunkt eines Backups. Aus einem Restore-Point holen Sie die ganze Maschine, einzelne
Dateien und Ordner, SQL-Server-Datenbanken oder Active-Directory-Objekte zurück. Dieses Kapitel zeigt, wie Sie einen
Restore-Point finden, was Sie aus ihm wiederherstellen können und wie Sie Restore-Points prüfen oder löschen.

Sie brauchen die Rolle Restore operator, global oder auf einer Objektgruppe, die die VM oder den Computer enthält.
Benutzer mit der Rolle SQL publisher arbeiten nur auf der Seite **SQL Server**; siehe
[SQL-Server-Datenbanken bereitstellen](sql-publishing.md).

## Was Ihre Rolle erlaubt {#what-your-role-allows}

| Rolle | Was Sie wiederherstellen können |
|---|---|
| Restore operator | Alles: ganze VMs, Computer als VMs, Dateien und Ordner (Download, in eine VM, auf eine Freigabe), SQL-Server-Datenbanken, Active-Directory-Objekte, Kubernetes-Namespaces, von Tape, Instant Recovery. |
| Restore operator auf einer Objektgruppe | Die VMs und Computer der Gruppe: eine VM über das Original oder als neue VM in den Pool oder das vCenter, aus dem sie gesichert wurde; Dateien als Download oder über den Agenten zurück in eine VM oder einen Computer der Gruppe; SQL-Server-Datenbanken von den VMs der Gruppe und auf sie; Active-Directory-Objekte, wenn der gesicherte und der laufende Domain Controller beide in Ihren Gruppen sind; Instant Recovery der VMs der Gruppe. |
| SQL publisher (auf einer Objektgruppe) | Kopien von SQL-Server-Datenbanken auf den Instanzen der Gruppe bereitstellen und .bak-Dateien exportieren. |
| Operator | Zusätzlich Restore-Points prüfen. |
| Administrator | Zusätzlich Restore-Points löschen. |

Ein Restore operator auf einer Objektgruppe kann keinen Computer als VM, keine Kubernetes-Namespaces und nichts von Tape
wiederherstellen, und er kann keine Dateien auf eine Freigabe oder über SSH wiederherstellen. Eine Aktion, die Ihre
Rolle nicht erlaubt, ist ausgegraut; fahren Sie mit der Maus darüber, um zu sehen, welche Rolle sie braucht. Siehe
[Was Ihre Rolle darf](your-role.md).

## Einen Restore-Point finden {#find-a-restore-point}

1. Öffnen Sie **Restore → Backups & Restore**. Mit einer Rolle nur auf Objektgruppen steht **Backups & Restore** direkt
   im Menü.
2. Wählen Sie oben **By job** oder **By VM** (**By VM or namespace**, sobald es Kubernetes-Namespaces gibt). **By job**
   zeigt einen Block pro Backup-Job; **By VM** zeigt jede VM einmal, mit all ihren Jobs.
3. Schränken Sie die Liste mit dem Suchfeld und den Filtern ein: **Jobs**, **Repository**, **Contains**,
   **Consistency**, **State**, **Newest point** und **Sort**. Wählen Sie auf einem Smartphone zuerst **Filters**.
4. Wählen Sie eine Zeile, um sie aufzuklappen. Sie zeigt alle Restore-Points der VM in diesem Job, die neuesten zuerst.

![Backups & Restore: eine Zeile pro VM, nach Job gruppiert, mit ihrem neuesten Restore-Point und dem, was er enthält](images/backups.png)

Die Zeile einer VM zeigt ihren neuesten Restore-Point und wie viele sie hat. Die Chips sagen Ihnen, was ein
Restore-Point enthält:

| Chip | Bedeutung |
|---|---|
| **application-consistent** | Die Anwendungen im Gast hatten alles auf den Datenträger geschrieben ([anwendungskonsistent](glossary.md#application-consistent)). |
| **crash-consistent** | Wie nach einem Stromausfall ([absturzkonsistent](glossary.md#crash-consistent)). Orange mit einer Warnung, wenn er anwendungskonsistent sein sollte. |
| **RAM** | Ein Snapshot mit Arbeitsspeicher: Die VM kann dort weiterlaufen, wo sie war. |
| **SQL-consistent** | SQL-Server-Datenbanken, jede Benutzerdatenbank anwendungskonsistent. Die Systemdatenbanken (master, model, msdb) zählen nicht. |
| **SQL 2/3 consistent** | Orange: Von drei Benutzerdatenbanken sind zwei anwendungskonsistent und eine nur absturzkonsistent. Der SQL-Server-Browser des Restore-Points sagt, warum. |
| **SQL 3** | Drei SQL-Server-Datenbanken, deren Konsistenz nicht erfasst wurde (Restore-Points früherer Versionen), oder nur Systemdatenbanken. |
| **AD** | Ein Domain Controller: Seine Active-Directory-Datenbank ist im Restore-Point. |
| **copy** | Eine Kopie, die ein [Copy-Job](copy-jobs.md) gemacht hat. Stellen Sie aus ihr wie aus jedem Restore-Point wieder her. |
| **on tape** | Eine Kopie liegt auch auf [Tape](tape.md). |

Eine Zeile mit **missed a run** hat seit dem letzten geplanten Lauf des Jobs keinen Restore-Point. **no restore point**
bedeutet, dass die VM im Job ist, aber jeder Lauf für sie fehlgeschlagen ist oder sie erst kürzlich hinzugefügt wurde.
Restore-Points gelöschter Jobs stehen unter **Without job**.

Wählen Sie zum Wiederherstellen **Restore**:
- **Restore** in der Zeile einer VM stellt aus ihrem neuesten Restore-Point wieder her.
- **Restore** an einem Restore-Point in der aufgeklappten Liste stellt aus genau diesem wieder her.

Beide öffnen ein Menü mit dem, was Sie aus diesem Restore-Point wiederherstellen können.

> [!TIP]
> Filter, Gruppierung und Sortierung sind Teil der Seitenadresse. Setzen Sie ein Lesezeichen auf eine gefilterte
> Ansicht, zum Beispiel jede VM, die einen Lauf verpasst hat, um sie später wieder zu öffnen.

## Was Sie wiederherstellen können {#what-you-can-restore}

Das Menü zeigt nur, was der Restore-Point enthält.

![Das Menü Restore einer SQL-Server-VM: die ganze VM, Dateien und Ordner oder SQL-Server-Datenbanken](images/restore-menu.png)

| Menüeintrag | Was er tut | Mehr dazu |
|---|---|---|
| **Entire VM** | Stellt die VM an ihrem Ort oder als neue VM wieder her. Der Assistent führt auch zu Instant Recovery. | [Eine ganze VM wiederherstellen](restore-vm.md) |
| **As a VM (XCP-ng, vSphere or Hyper-V)** | Stellt einen physischen Computer als neue VM wieder her. | [Einen Computer als VM wiederherstellen](restore-vm.md#restore-a-computer-as-a-vm) |
| **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)** | Startet einen Computer als VM direkt aus dem Backup, innerhalb von Minuten. | [Instant Recovery](instant-recovery.md) |
| **Files and folders** | Öffnet den Restore-Point in einem Dateibrowser: Dateien herunterladen oder in die VM oder auf eine Freigabe wiederherstellen. | [Dateien und Ordner](file-restore.md) |
| **SQL Server databases** | Stellt die Datenbanken des Restore-Points wieder her, stellt sie bereit oder exportiert sie. | [SQL-Server-Datenbanken](sql-server.md) |
| **Active Directory objects** | Vergleicht das Backup eines Domain Controllers mit dem Live-Verzeichnis und stellt Objekte und Gruppenrichtlinien wieder her. | [Active Directory](active-directory.md) |
| **Namespace, apps or PVCs**, **Files and folders of a PVC**, **Objects: compare and pick** | Stellt einen Kubernetes-Namespace oder Teile davon wieder her. | [Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md) |
| **Whole cluster from this run** | Stellt einen ganzen Kubernetes-Cluster aus einem Backup-Lauf wieder her: erst seine clusterweiten Objekte, dann seine Namespaces. | [Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md) |

Ein Restore-Point, der nur auf Tape liegt, wird unter **Storage Hardware → Tape**, Reiter **On tape**, wiederhergestellt.
Siehe [Eine VM von Tape wiederherstellen](restore-vm.md#restore-a-vm-from-tape).

Jeder Restore läuft als [Session](glossary.md#session). Wenn Sie einen starten, öffnet sich seine Seite mit dem
Fortschritt und dem Log; später finden Sie ihn unter **History**.

## SQL-Server-Datenbanken {#sql-server-databases}

Es gibt zwei Wege zu SQL-Server-Datenbanken:
- **Restore** → **SQL Server databases** an einem Restore-Point öffnet die Datenbanken dieses Restore-Points. Sie stellen
  eine Datenbank als neue oder über die ursprüngliche wieder her, stellen sie für eine Weile bereit oder exportieren sie.
- **Restore → SQL Server** listet jede Datenbank im Katalog mit ihrer Log-Kette. Öffnen Sie eine, um sie auf den
  Zeitpunkt eines ihrer Restore-Points wiederherzustellen oder auf jede Sekunde, die ihre Log-Backups abdecken.

Beide Wege beschreibt [SQL-Server-Datenbanken](sql-server.md).

Benutzer mit der Rolle SQL publisher arbeiten nur mit der Seite **SQL Server**. Sie stellen Kopien von Datenbanken auf
den Instanzen ihrer Objektgruppen bereit und exportieren .bak-Dateien, stellen aber nichts über eine Datenbank wieder
her. Siehe [SQL-Server-Datenbanken bereitstellen](sql-publishing.md).

## Einen Restore-Point prüfen {#verify-a-restore-point}

Die Prüfung liest jeden Block eines Restore-Points aus dem Repository und kontrolliert ihn. Sie brauchen die Rolle
Operator, global oder auf einer Objektgruppe, die die VM oder den Computer enthält. Restore-Points von
Kubernetes-Namespaces brauchen die globale Rolle.

1. Öffnen Sie **Restore → Backups & Restore**.
2. Wählen Sie die Zeile der VM, um sie aufzuklappen.
3. Öffnen Sie das Menü des Restore-Points (**⋮**).
4. Wählen Sie **Verify all data**.

Eine Meldung sagt, dass die Prüfung begonnen hat. Wenn sie fertig ist, sagt eine zweite Meldung, dass alle Blöcke
intakt sind, oder sie listet die ersten gefundenen Probleme. Findet die Prüfung Probleme, stellen Sie aus einem anderen
Restore-Point wieder her und bitten Sie einen Administrator, das Repository zu prüfen.

## Einen Restore-Point löschen {#delete-a-restore-point}

Sie brauchen die Rolle Administrator. Aus einem gelöschten Restore-Point lässt sich nichts wiederherstellen, und er lässt
sich nicht zurückholen.

1. Öffnen Sie **Restore → Backups & Restore**.
2. Wählen Sie die Zeile der VM, um sie aufzuklappen.
3. Öffnen Sie das Menü des Restore-Points (**⋮**).
4. Wählen Sie **Delete restore point**.
5. Bestätigen Sie mit **Delete**.

Das brauchen Sie selten: Jeder Job löscht seine älteren Restore-Points nach jedem Lauf selbst, gemäß seiner Aufbewahrung
(siehe [Backup-Jobs](backup-jobs.md)). Wird ein Job gelöscht, bleiben seine Restore-Points unter **Without job**, bis
Sie sie löschen. Wie Sie alle Restore-Points eines Jobs, eines Objekts oder ohne Job auf einmal löschen, steht unter
[Backups aus einem Repository löschen](repositories.md#delete-backups-from-a-repository).

> [!NOTE]
> Ein Restore-Point, den ein offener Dateibrowser oder eine laufende Instant Recovery nutzt, bleibt erhalten, bis diese
> enden.
>
> Ein Restore-Point in einem S3-Repository mit [unveränderlichen Restore-Points](s3-repositories.md#object-lock) zeigt
> **immutable until …**. Bis dahin kann ihn niemand löschen, und **Delete restore point** ist ausgegraut.
