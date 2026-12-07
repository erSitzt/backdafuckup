---
audience: [everyone]
group: start
order: 10
translated-from: c35647fe6492
---
# So arbeitet backdafuckup

Dieses Kapitel erklärt die Teile von backdafuckup und wie sie zusammenspielen. Lesen Sie es einmal; die anderen
Kapitel bauen darauf auf.

## Quellen {#sources}

Eine Quelle ist das, was Sie sichern:
- die VMs eines **XCP-ng- oder XenServer-Pools** ([XCP-ng- und XenServer-Pools](xcp-ng-pools.md));
- die VMs eines **VMware vCenters** ([VMware vSphere](vsphere.md));
- die Namespaces eines **Kubernetes-Clusters** ([Kubernetes-Cluster](kubernetes.md));
- **physische Computer** mit dem backdafuckup-Agenten ([Physische Computer](computers.md)).

Administratoren verbinden Quellen unter **Sources**.

## Backup-Jobs, Sessions und Restore-Points {#backup-jobs-sessions-and-restore-points}

Ein [Backup-Job](glossary.md#backup-job) legt fest, was gesichert wird, wohin und wann. Jeder Lauf eines Jobs ist eine
[Session](glossary.md#session): Sie macht einen Snapshot, liest die Datenträger, speichert die Daten und entfernt den
Snapshot wieder. **History** listet jede Session mit ihrem Log.

Jeder Lauf hinterlässt einen [Restore-Point](glossary.md#restore-point) je VM, Namespace oder Computer. Der erste Lauf
liest alles. Spätere Läufe sind [inkrementell](glossary.md#incremental): Sie lesen nur, was sich seit dem letzten Lauf
geändert hat. Trotzdem ist jeder Restore-Point für sich vollständig; Sie stellen ihn ohne seine Vorgänger wieder her.
Der Job löscht Restore-Points, die älter sind, als seine Aufbewahrung erlaubt.

## Repositories {#repositories}

Ein [Repository](glossary.md#repository) hält die Restore-Points. Die Daten werden dedupliziert und komprimiert: Ein
Block, der schon gespeichert ist, wird nicht noch einmal gespeichert, auch wenn er von einer anderen VM kommt. Ein
Repository kann sein:
- ein Verzeichnis auf dem Backup-Server oder auf Speicher an einem Backup-Proxy ([Repositories](repositories.md));
- ein S3-Bucket ([S3-Repositories](s3-repositories.md));
- mehrere Volumes, die wie eines arbeiten ([Scale-out-Repositories](scale-out.md)).

Ein Repository beschreibt sich selbst: Nach dem Verlust des Backup-Servers importiert eine neue Installation seine
Restore-Points.

## Backup-Proxys {#backup-proxies}

Ein [Backup-Proxy](glossary.md#backup-proxy) liest Datenträger und schreibt Backups für den Backup-Server, nah an den
Daten. Ein Proxy mit Zugang zum Storage-Netzwerk liest die Datenträger von VMs direkt; ein Repository auf dem eigenen
Speicher eines Proxys hält die Backup-Daten vom Backup-Server fern. Siehe [Backup-Proxys](proxies.md).

## Gast-Agenten {#guest-agents}

Der backdafuckup-Agent in einer Windows-VM macht Backups
[anwendungskonsistent](glossary.md#application-consistent): Er bittet die Anwendungen, vor dem Snapshot alles auf den
Datenträger zu schreiben. Außerdem sichert er SQL-Server-Logs zwischen den Image-Backups und stellt Dateien zurück in
die VM wieder her. Siehe [Gast-Agenten](guest-agents.md).

## Restores {#restores}

Aus einem Restore-Point können Sie wiederherstellen:
- eine ganze VM, an ihrem ursprünglichen Ort oder als neue VM ([Eine ganze VM wiederherstellen](restore-vm.md));
- eine VM, die innerhalb von Minuten direkt aus dem Backup läuft ([Instant Recovery](instant-recovery.md));
- Dateien und Ordner ([Dateien und Ordner](file-restore.md));
- SQL-Server-Datenbanken, auch auf einen Zeitpunkt ([SQL-Server-Datenbanken](sql-server.md));
- Active-Directory-Objekte ([Active Directory](active-directory.md));
- Kubernetes-Namespaces, Apps und Volumes ([Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md)).

## Weitere Kopien {#more-copies}

Ein Copy-Job kopiert Restore-Points in ein zweites Repository, zum Beispiel an einem anderen Standort oder bei einem
S3-Anbieter ([Backup-Copy-Jobs](copy-jobs.md)). Tape-Jobs schreiben sie auf Tape ([Tape](tape.md)).

## Wer was darf {#who-may-do-what}

Jeder Benutzer hat eine Rolle: Read-only, Restore operator, Operator oder Administrator. Eine Rolle kann auch nur für
einige VMs gelten, und SQL publisher stellen Datenbankkopien für Tests bereit. Siehe [Was Ihre Rolle darf](your-role.md).
