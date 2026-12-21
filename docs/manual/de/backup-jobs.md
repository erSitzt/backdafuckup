---
audience: [administrator, operator]
group: back-up
order: 20
translated-from: 3533af3ecb9a
---
# Backup-Jobs

Ein [Backup-Job](glossary.md#backup-job) legt fest, was gesichert wird, wohin und wann: VMs eines Pools, vCenters oder
Hyper-V-Hosts oder -Clusters, Namespaces eines Kubernetes-Clusters oder Computer; ein Repository; und ein Zeitplan.
Administratoren legen Jobs an und ändern sie. Operatoren starten sie, pausieren sie und verfolgen ihre Sessions.

![Backup Jobs: die Jobs eines Pools, eines vCenters und eines Kubernetes-Clusters mit ihren Zeitplänen und Ergebnissen, darunter die Copy- und Tape-Jobs](images/jobs.png)

Sie brauchen:
- eine Quelle: einen Pool, ein vCenter oder einen Hyper-V-Host oder -Cluster (siehe
  [XCP-ng- und XenServer-Pools](xcp-ng-pools.md), [VMware vSphere](vsphere.md) und [Microsoft Hyper-V](hyper-v.md)),
  einen Kubernetes-Cluster (siehe [Kubernetes-Cluster](kubernetes.md)) oder Computer mit
  dem Agenten (siehe [Physische Computer](computers.md));
- ein Repository unter **Backup Infrastructure → Repositories** (siehe [Repositories](repositories.md)).

Dieses Kapitel beschreibt Jobs für VMs und Computer. Die Schritte, die für Kubernetes-Namespaces anders sind, stehen in
[Kubernetes-Cluster](kubernetes.md).

## Einen Backup-Job anlegen {#create-a-backup-job}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Jobs** und wählen Sie **New job**.
2. Benennen Sie den Job im Schritt **Name** und wählen Sie, was er sichert (siehe
   [Der Name und was der Job sichert](#the-name-and-what-the-job-backs-up)). Wählen Sie **Next**.
3. Wählen Sie die VMs oder Computer (siehe [Virtuelle Maschinen](#virtual-machines) oder [Computer](#computers)).
   Wählen Sie **Next**.
4. Wählen Sie im Schritt **Storage and processing** das Repository und wie lange Restore-Points behalten werden, und
   prüfen Sie die Abschnitte darunter (siehe [Speicher und Verarbeitung](#storage-and-processing)). Wählen Sie **Next**.
5. Wählen Sie, wann der Job läuft (siehe [Zeitplan](#schedule)). Wählen Sie **Next**.
6. Prüfen Sie im Schritt **Summary** die Einstellungen. Lassen Sie **Job enabled** eingeschaltet und wählen Sie
   **Create job**.

Die Punkte oben im Editor zeigen die Schritte und darunter, was Sie dort gewählt haben. Wählen Sie einen Punkt, um zu
seinem Schritt zu wechseln. Beim Vorwärtsgehen wird jeder Schritt dazwischen geprüft: Ein fehlender Name, keine
gewählte VM, kein Repository oder eine Uhrzeit, die nicht `HH:mm` ist, hält mit einer Meldung an diesem Schritt an.
Nichts wird vor **Create job** gespeichert; **Cancel** verlässt den Editor ohne zu speichern.

Der erste Lauf eines Jobs ist ein Vollbackup. Spätere Läufe sind [inkrementell](glossary.md#incremental); jeder
Restore-Point ist trotzdem für sich vollständig.

### Der Name und was der Job sichert {#the-name-and-what-the-job-backs-up}

- **Name:** wie der Job in Listen, Sessions und Benachrichtigungen erscheint.
- **Description:** optional; wofür der Job da ist oder wen man dazu fragt.
- **What the job backs up:** **Virtual machines**, **Kubernetes namespaces** oder **Computers**.

> [!NOTE]
> Ein gespeicherter Job behält, was er sichert. Für eine andere Art legen Sie einen neuen Job an.

### Virtuelle Maschinen {#virtual-machines}

1. Wählen Sie den **Pool, vCenter or Hyper-V**. Ein Job sichert VMs eines Pools, vCenters oder Hyper-V-Hosts oder
   -Clusters.
2. Wählen Sie die VMs. **Filter VMs** schränkt die Liste ein. Die Liste zeigt den Betriebszustand jeder VM und ihre
   Datenträger mit ihrer Größe. **Selected (N)** oben wechselt zu den gewählten VMs in der Reihenfolge, in der der Job
   sie startet (siehe [Startreihenfolge](#start-order)), mit den **Settings** jeder VM (siehe
   [Einstellungen je VM](#settings-per-vm)).
3. Schalten Sie unter XCP-ng für eine gewählte VM **With memory** ein, um ihren Snapshot mit RAM zu machen. Die VM
   pausiert während des Snapshots, bekommt keine Gastverarbeitung, und jeder Restore-Point enthält ihren RAM; siehe
   [Snapshots mit Arbeitsspeicher](xcp-ng-pools.md#snapshots-with-memory). vSphere- und Hyper-V-VMs haben keinen
   solchen Schalter.

![Der Job-Editor im zweiten Schritt: die VMs des Pools, vier davon für den Job gewählt](images/job-editor.png)

Die Liste zeigt die VMs nach dem letzten Scan des Pools. Nachdem Sie VMs angelegt haben, scannen Sie den Pool neu
(siehe [Einen Pool neu scannen](xcp-ng-pools.md#rescan-a-pool)).

Eine VM des Jobs, die der Scan nicht mehr findet, weil sie gelöscht oder aus dem Bereich der Verbindung verschoben
wurde, bleibt im Job. Ein Hinweis über der Liste nennt sie, und sie ist mit **not in** und dem Namen der Quelle
markiert. **Remove from the job** im Hinweis entfernt alle solchen VMs; das **×** einer Zeile in der Ansicht
**Selected** entfernt diese eine. Für Namespaces und Computer gilt dasselbe.

### Startreihenfolge {#start-order}

**Selected (N)** über der Liste zeigt die gewählten VMs, Namespaces oder Computer in der Reihenfolge, in der der Job sie
startet. Verschieben Sie einen Eintrag mit den Pfeilen nach vorn oder hinten; neu gewählte kommen ans Ende. Wenn
weniger gleichzeitig laufen können als gewählt sind (**VMs processed in parallel**), geht ein freier Platz an den
nächsten in der Liste. Es ist die Reihenfolge, in der sie starten: Eine VM weiter unten kann zuerst fertig sein.

### Einstellungen je VM {#settings-per-vm}

**Settings** in der Ansicht **Selected** öffnet, was für eine VM vom Job abweicht. Jedes Feld beginnt wie im Job, und
nur was Sie ändern, wird behalten. Die Liste zeigt es als Chips, zum Beispiel *Fails if not frozen* oder
*Logs every 15 min*, und **Reset to the job** entfernt es. Nur VMs haben eigene Einstellungen; Namespaces und Computer
folgen ihrem Job.

- **Gastverarbeitung:**
  - **Guest processing:** aus für diese VM. Der Schalter des Jobs schaltet die Gastverarbeitung für alle seine VMs ein,
    eine VM kann sie also nicht einschalten, wenn der Job sie aus hat.
  - **If the guest cannot be frozen**, **Method**, **Install the agent where it is missing, with**,
    **SQL Server account** und **SQL Server backup type:** wie beim Job (siehe [Gastverarbeitung](#guest-processing)),
    nur für diese VM.
- **SQL Server:**
  - **Log backups:** an oder aus für diese VM. An funktioniert auch, wenn der Job sie aus hat; dann gelten die Zeitpläne
    des Jobs für Voll- und Systemdatenbank-Backups. Die Log-Backups einer VM laufen nur in einem Job.
  - **Every:** das eigene Intervall dieser VM.
  - **Databases the log backups leave out:** zusätzlich zu denen des Jobs. Die Liste zeigt die Datenbanken der VM,
    sobald ein Backup sie gefunden hat; die des Jobs sind angehakt und ausgegraut.
- **Datenträger:** welche Datenträger dieser VM das Backup liest. Der Job hat dafür keine eigene Einstellung.
  - **All disks:** die Voreinstellung.
  - **Only the system disk:** der Datenträger, von dem die VM startet, markiert mit *System disk*. Unter vSphere ist das
    der Datenträger im Slot `scsi0:0`, sonst der erste; unter Hyper-V der erste nach Controller und Slot. Unter XCP-ng
    ist es der erste Datenträger (Device 0) einer VM im HVM-Modus, so laufen Windows und die meisten Linux-VMs; nur eine
    PV-VM startet von dem als bootfähig markierten Datenträger.
  - **Leave out selected disks:** Haken Sie die auszulassenden Datenträger an. Die Liste kommt vom Pool, vCenter oder
    Hyper-V-Host, wenn Sie den Reiter öffnen. Ein später zur VM hinzugefügter Datenträger wird gesichert. Datenträger,
    die kein Backup liest (markiert mit `[NOBAK]`, unabhängige Datenträger, Pass-through-Datenträger unter Hyper-V),
    lassen sich nicht anhaken.

  Ein Restore legt die ausgelassenen Datenträger leer an; was auf ihnen liegt, ist nicht im Restore-Point. Wenn Sie den
  Systemdatenträger auslassen, warnt der Dialog: Die wiederhergestellte VM startet nicht. Unter vSphere und Hyper-V
  bleiben die ausgelassenen Datenträger im Snapshot oder Checkpoint der VM, solange das Backup läuft, werden aber nicht
  gelesen. Ein Datenträger, den Sie wieder aufnehmen, wird beim nächsten Backup vollständig gelesen. Wenn ein Restore
  die VM an ihrem ursprünglichen Ort ersetzt, lässt der Job die Datenträger der wiederhergestellten VM in denselben
  Slots aus. Ein Datenträger, den die Liste nennt, den die VM aber nicht mehr hat, wird ignoriert, und das Session-Log
  warnt davor.

Unter **Guest processing** und **SQL Server backups (log chain)** nennt ein Hinweis die VMs, die dort eigene
Einstellungen haben. Das Speichern lehnt Einstellungen ab, die nicht funktionieren können, und nennt die VM, zum
Beispiel SQL-Server-Backups ohne Konto. Das Session-Log jedes Backups hat eine Zeile für jede VM mit eigenen
Einstellungen.

### Computer {#computers}

Wählen Sie die Computer. **Filter computers** schränkt die Liste ein; sie zeigt das Betriebssystem jedes Computers und
den Zustand seines Agenten. Ein Computer erscheint, sobald sich sein Agent registriert hat (siehe
[Physische Computer](computers.md)).

### Speicher und Verarbeitung {#storage-and-processing}

- **Backup repository:** wohin die Restore-Points gehen. Die Liste zeigt den freien Platz jedes Repositorys. Für ein
  Scale-out-Repository wählen Sie das Scale-out-Repository selbst; es legt jede VM auf einen seiner Extents.
- **Restore points to keep:** wie viele Restore-Points jeder VM oder jedes Computers der Job behält. Ältere werden nach
  jedem Lauf gelöscht.
- **Keep longer:** **Weekly**, **Monthly** und **Yearly** behalten zusätzliche Restore-Points länger (siehe
  [Aufbewahrung](#retention)).

Für VMs folgen drei Abschnitte; jeder zeigt eine Zusammenfassung seiner Einstellungen im Titel:
- [Transport und Leistung](#transport-and-performance): wie die Datenträger gelesen werden, wie viele gleichzeitig,
  Wiederholungen, Backup-Proxys und Backup aus Storage-Snapshots;
- [Gastverarbeitung](#guest-processing): anwendungskonsistente Backups über den Agenten;
- [SQL-Server-Backups (Log-Kette)](#sql-server-backups-log-chain): Log-Backups von SQL-Server-Datenbanken zwischen den
  Image-Backups.

**Guest processing** und **SQL Server backups (log chain)** zeigen **On** oder **Off**. Für Computer treten die
Einstellungen der [Computer-Jobs](#computer-jobs) an ihre Stelle.

### Aufbewahrung {#retention}

Die [Aufbewahrung](glossary.md#retention) eines Jobs gilt für jede VM und jeden Computer einzeln:
- Die neuesten Restore-Points, so viele wie **Restore points to keep**, bleiben immer.
- **Weekly:** Daneben bleibt der neueste Restore-Point jeder von so vielen zurückliegenden Wochen. Wochen beginnen am
  Montag.
- **Monthly** und **Yearly:** dasselbe für Monate und Jahre.
- 0 behält keinen dieser Art. Die laufende Woche, der laufende Monat und das laufende Jahr zählen mit. Eine Woche ohne
  Restore-Point zählt nicht, eine ausgefallene Woche kostet also keinen Wochenpunkt.
- Wochen, Monate und Jahre werden in der Zeitzone des Job-Zeitplans gezählt.

Zum Beispiel behält ein täglicher Job mit 14 Restore-Points, 4 wöchentlichen und 12 monatlichen die täglichen Punkte
der letzten zwei Wochen und daneben den neuesten Punkt jeder der letzten 4 Wochen und der letzten 12 Monate.

SQL-Server-Log-Backups reichen nur bis zum ältesten der neuesten Restore-Points zurück. Ein wöchentlicher, monatlicher
oder jährlicher Punkt behält seine Datenbanken so, wie sie in seinem Snapshot waren.

### Transport und Leistung {#transport-and-performance}

Für XCP-ng-Pools:
- **Disk transport:** **Automatic (NBD, otherwise HTTP export)**, **NBD only** oder **HTTP export only** (siehe
  [Datenträger-Transport](xcp-ng-pools.md#disk-transport)).
- **VMs in parallel:** wie viele VMs der Job gleichzeitig sichert. Voreinstellung 2.
- **Disks per VM in parallel:** wie viele Datenträger einer VM gleichzeitig gelesen werden. Jeder Datenträger ist ein
  eigener Stream. Voreinstellung 2.
- **NBD connections per disk:** Voreinstellung 4. Halten Sie VMs × Datenträger × Verbindungen bei 16 oder darunter, der
  Zahl der NBD-Verbindungen, die XCP-ng zulässt.
- **Retries for failed VMs:** wie oft die Session die fehlgeschlagenen VMs nach kurzer Wartezeit erneut versucht.
  Voreinstellung 2.

Parallele Streams beschleunigen den HTTP-Export, der pro Stream begrenzt ist, bis das Netzwerk voll ist: Auf einer
1-Gbit/s-Leitung erreichen schon etwa zwei Streams die Leitungsrate.

Für vCenter werden die Datenträger über einen Backup-Proxy gelesen (siehe [VMware vSphere](vsphere.md)):
- **VMs in parallel**, **Disks per VM in parallel** und **Retries for failed VMs** wie oben, dazu
  **Connections per disk**.
- **Backup proxies:** **Automatic** (keiner gewählt) nutzt jeden Proxy, der die Datastores der VM sieht, zuerst den, der
  das Repository des Jobs hält. Gewählte Proxys: Nur diese lesen die Datenträger. Siehe
  [Wie ein Job seinen Proxy wählt](vsphere.md#how-a-job-chooses-its-proxy).

Für Hyper-V-Hosts und -Cluster liest der [Host-Agent](glossary.md#host-agent) des Hosts, auf dem die VM läuft, die
Datenträger aus ihrem [Recovery-Checkpoint](glossary.md#recovery-checkpoint). Mit [RCT](glossary.md#rct) lesen spätere
Backups nur die seit dem vorigen geänderten Blöcke (siehe
[Was ein Hyper-V-Backup tut](hyper-v.md#what-a-hyper-v-backup-does)):
- **VMs in parallel**, **Disks per VM in parallel** und **Retries for failed VMs** wie oben.
- Ein Transport oder Backup-Proxy ist nicht zu wählen, und es gibt kein Backup aus Storage-Snapshots. Der Titel des
  Abschnitts sagt "Read by the host agents".

Für XCP-ng-Pools und vCenter:
- **Backup from storage snapshots:** VMs, deren Datenträger auf eingeschalteten Volumes eines Storage-Systems liegen,
  werden aus einem Snapshot des Arrays gelesen. Dazu gehören **Limit VMs per array snapshot to** und
  **Failover to standard backup**. Siehe [In einem Job einschalten](storage-snapshots.md#turn-it-on-in-a-job).

### Gastverarbeitung {#guest-processing}

Schalten Sie **Application-consistent backups through the backdafuckup agent** für
[anwendungskonsistente](glossary.md#application-consistent) Backups von Windows-VMs ein. Ohne diese Einstellung sind
Backups [absturzkonsistent](glossary.md#crash-consistent), wie nach einem Stromausfall. Wie das funktioniert und was der
Agent braucht: [Gast-Agenten](guest-agents.md).

- **Method:**
  - **VSS for every VM:** alle VSS-fähigen Anwendungen (SQL Server, Active Directory, Exchange, Dateien). Windows hält
    die Schreibzugriffe höchstens 10 Sekunden an; dauert der Snapshot länger, ist das Backup absturzkonsistent.
  - **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs:** In VMs mit SQL Server 2022 oder neuer
    hält der Agent die Schreibzugriffe der Datenbanken an, bis der Snapshot fertig ist, ohne die 10-Sekunden-Grenze.
    Alle anderen VMs nutzen VSS.
    Siehe [Der SQL-Server-Snapshot](guest-agents.md#the-sql-server-snapshot).
- **SQL Server account** (nur SQL-Server-Snapshot): ein Windows-Konto oder SQL-Server-Login, das auf den Instanzen
  `sysadmin` ist (siehe [Zugangsdaten](credentials.md)).
- **SQL Server backup type** (nur SQL-Server-Snapshot): **Full backup (in the backup chain)** oder
  **Copy-only backup (outside the backup chain)** (siehe [SQL-Server-Backup-Typ](guest-agents.md#sql-server-backup-type)).
- **If the guest cannot be frozen:** **Back up crash-consistently and warn** (die Voreinstellung) oder **Fail the VM**.
  Eine fehlgeschlagene VM wird mit den Wiederholungen des Jobs erneut versucht.
- **Install the agent where it is missing, with:** ein Windows-Administratorkonto; der Job installiert den Agenten
  während des Laufs über SMB. Lassen Sie das Feld leer, um Agenten selbst zu installieren.

In vSphere-VMs ohne den Agenten stellen stattdessen die VMware Tools den Snapshot still: VSS unter Windows, eingefrorene
Dateisysteme unter Linux (nur dateisystemkonsistent). VMs mit **With memory** bekommen keine Gastverarbeitung. Eine VM
kann von diesen Einstellungen abweichen oder die Gastverarbeitung ausschalten: siehe
[Einstellungen je VM](#settings-per-vm).

Unter Hyper-V arbeitet die Gastverarbeitung auf eine von zwei Arten (siehe
[Was ein Hyper-V-Backup tut](hyper-v.md#what-a-hyper-v-backup-does)):
- **Mit dem backdafuckup-Agenten in der VM:** Der Agent führt VSS im Gast aus, mit SQL Server und Active Directory wie
  auf den anderen Plattformen, und Hyper-V erstellt den Checkpoint, während der Gast eingefroren ist. Das eigene VSS von
  Hyper-V wird dann nicht genutzt.
- **Ohne den Agenten:** Der Integrationsdienst **Backup (volume shadow copy)** im Gast führt VSS aus, und der Checkpoint
  ist anwendungskonsistent. Fehlt er oder schlägt er fehl, wird der Checkpoint absturzkonsistent erstellt und die
  Session warnt, oder die VM schlägt mit **Fail the VM** fehl.

Mit ausgeschalteter Gastverarbeitung sind Hyper-V-Checkpoints absturzkonsistent; der Integrationsdienst wird nicht
genutzt. Mit eingeschalteter nennt der Titel des Abschnitts zusätzlich
"Hyper-V integration services without the agent".

### SQL-Server-Backups (Log-Kette) {#sql-server-backups-log-chain}

Schalten Sie **Log, full and system database backups through the agent in the VMs** ein, um die Transaktionslogs der
SQL-Server-Datenbanken in den VMs des Jobs zu sichern. Datenbanken lassen sich dann auf jede Sekunde wiederherstellen
(siehe [SQL-Server-Datenbanken](sql-server.md)). Der Agent sichert die Logs jeder Datenbank im Wiederherstellungsmodell
FULL oder BULK_LOGGED, sendet die Dateien an das Repository und löscht sie danach in der VM.

> [!IMPORTANT]
> Genau ein Werkzeug darf Log-Backups einer Datenbank machen. Schalten Sie die Log-Backups von Wartungsplänen,
> Ola-Hallengren-Jobs und anderen Backup-Produkten aus, auch das Abschneiden der Logs durch andere Image-Backup-Produkte.
> Deren Vollbackups schaden nicht, solange sie Copy-only sind. Die Session warnt vor Backups anderer Werkzeuge.

Die Einstellungen:
- **SQL Server account:** ein Windows-Konto oder SQL-Server-Login, das auf den Instanzen `sysadmin` ist. Mit dem
  SQL-Server-Snapshot als Methode der Gastverarbeitung wird das dort gewählte Konto verwendet.
- **Log backups:** **Every** 5, 15, 30 oder 60 Minuten, oder **Longer (minutes)** von 60 bis 1440. Das Intervall ist
  das Höchstmaß an Daten, das ein Restore verlieren kann. Die Läufe beginnen zu festen Zeiten ab Mitternacht in der
  Zeitzone des Jobs: alle 15 Minuten heißt :00, :15, :30 und :45.
- **Full backups of the databases:** ein natives Vollbackup (geprüft) nach einem **Schedule**: **Never**, **Daily** oder
  **On selected weekdays**, zu einer **Time (HH:mm)**. Es ist die Basis der Log-Kette, wo es keinen SQL-Server-Snapshot
  gibt: SQL Server vor 2022 oder VSS als Methode. Ein Restore braucht das neueste Vollbackup vor dem Zeitpunkt und jedes
  Log-Backup danach.
  - **Also for databases whose base is the SQL Server snapshot of the image backup:** Vollbackups für jede Datenbank
    machen.
  - **Start a missing or broken log chain with a full backup at once** (standardmäßig an): für neue Datenbanken, nach
    einem Wechsel auf das Wiederherstellungsmodell SIMPLE und zurück oder nach dem Log-Backup eines anderen Werkzeugs.
    Ohne diese Einstellung beginnt die Kette erst mit dem nächsten geplanten Voll- oder Image-Backup neu.
- **System databases (master, msdb, model):** **Full backups** nach eigenem Zeitplan, standardmäßig täglich.
- **Databases and files:** **Leave out databases** und der **Folder in the VM for the backup files until they are sent**.
  Leer: ein Unterordner `backdafuckup` im Backup-Ordner der Instanz. Der Dienst von SQL Server muss dort schreiben
  können.

Log-Backups laufen in ihrem Intervall, unabhängig vom Zeitplan des Jobs. **Backup Jobs** listet sie unter
**SQL Server backups** mit dem nächsten Log-, Voll- und System-Backup jeder VM. Alle Läufe eines Tages bilden eine
Session.

Was gesichert wird und was nicht:
- Datenbanken im Wiederherstellungsmodell SIMPLE bekommen keine Log-Backups; sie lassen sich nur auf die Zeitpunkte
  ihrer Vollbackups wiederherstellen.
- Datenbank-Snapshots, schreibgeschützte, offline geschaltete und im Restore befindliche Datenbanken sowie Replikate von
  Verfügbarkeitsgruppen werden ausgelassen.
- Ist der Backup-Server nicht erreichbar, pausieren die Log-Backups und das Log wächst in der VM. Dateien, deren Upload
  fehlschlug, warten in der VM und werden beim nächsten Lauf zuerst gesendet.
- Es gibt keine differenziellen Backups und keine Unterstützung für Verfügbarkeitsgruppen oder
  Failovercluster-Instanzen.

### Computer-Jobs {#computer-jobs}

Für einen Job, der Computer sichert, hat der Schritt **Storage and processing** statt der drei Abschnitte diese
Einstellungen.

**Was gesichert wird:**
- **The whole computer: every fixed disk as an image**, die Voreinstellung. Ein Restore-Point enthält jeden festen
  Datenträger; Sie stellen ihn als Dateien oder als VM wieder her.
- **Folders, file by file, restored as files**. Dann wählen und tragen Sie ein:
  - **Known folders of every user profile, wherever it keeps them (also when moved to OneDrive):** Desktop, Documents,
    Pictures, Downloads, Music, Videos und Favorites. Neue Jobs beginnen mit Desktop, Documents und Pictures. Der Agent
    findet jeden davon in jedem Profil auf dem Computer, auch dort, wohin OneDrive oder eine Richtlinie ihn verschoben
    hat (siehe [Bekannte Ordner und OneDrive](computers.md#known-folders-and-onedrive)).
  - **Further folders, one per line:** absolute Pfade auf jedem Computer, zum Beispiel `D:\Data`. Ein Ordner, den ein
    Computer nicht hat, wird mit einer Warnung ausgelassen. Ein Ordner-Job braucht einen bekannten Ordner oder einen
    Ordner.
  - **Leave out, one per line:** Namen oder Pfadenden, mit den Platzhaltern `*` und `?`, zum Beispiel `*.tmp`, oder
    `AppData\Local\Temp` für diesen Ordner in jedem Profil.
  - **Always read, one per line:** Dateien, die bei jedem Lauf gelesen werden, auch wenn sie unverändert aussehen;
    Masken wie unter **Leave out**. Neue Jobs beginnen mit `*.ost`, `*.pst`, `*.sqlite` und `*.db`. Die geladenen
    Registry-Hives werden ohnehin bei jedem Lauf gelesen (siehe
    [Wie Änderungen gefunden werden](computers.md#how-changes-are-found)).
  - **Read every file every (days):** standardmäßig 7; ein Lauf liest einmal in so vielen Tagen jede Datei. 0: nie.

**Auf den Computern:**
- **VSS copy-only:** standardmäßig an. Aus macht es zu einem vollen VSS-Backup, sodass Writer wie SQL Server und
  Exchange es verbuchen.
- **Leave out USB disks:** standardmäßig an.
- **Read at background priority, so the user keeps working undisturbed** standardmäßig an.
- **Back up a computer that was off as soon as it is online, until the next run** standardmäßig an (siehe
  [Computer, die aus sind](computers.md#computers-that-are-off)).
- **Upload limit per computer (Mbit/s)**: wie viel jeder Computer senden darf; 0 sendet mit voller Geschwindigkeit.
- **Wait for a computer that is off (minutes):** wie lange ein Lauf darauf wartet, dass ein Computer online kommt.
  Voreinstellung 10.
- **Computers in parallel:** Voreinstellung 2.
- **Retries:** Voreinstellung 2.

Computer-Backups machen ihre VSS-Schattenkopien mit allen Writern und brauchen daher keine Gastverarbeitung. Wie ein Lauf
abläuft: [Wie ein Lauf abläuft](computers.md#how-a-run-works).

### Zeitplan {#schedule}

Wählen Sie eines:
- **Run manually:** Der Job läuft nur, wenn ihn jemand unter **Backup Jobs** oder über die API startet.
- **Daily:** jeden Tag zur **Time (HH:mm)**.
- **On selected weekdays:** Wählen Sie die **Weekdays** (Montag bis Freitag sind vorausgewählt) und die
  **Time (HH:mm)**.

**Time zone** ist die Zeitzone des Zeitplans, als IANA-Name wie `America/New_York`. Prüfen Sie sie: Sie gilt auch für
die wöchentlichen, monatlichen und jährlichen Restore-Points und für die Zeiten der SQL-Server-Log-Backups. Neue Jobs
laufen täglich um 22:00.

### Zusammenfassung {#summary}

Die Zusammenfassung zeigt den Job, was er in seiner Startreihenfolge sichert, die Einstellungen von VMs, die vom Job
abweichen, Speicher und Aufbewahrung sowie die Einstellungen zu Konsistenz und SQL Server. Prüfen Sie sie, dann:
- **Job enabled:** standardmäßig an. Ein Job, der nicht aktiviert ist, wird gespeichert, läuft aber nicht nach seinem
  Zeitplan.
- Wählen Sie **Create job** (oder **Save job** bei einem geänderten Job).

> [!NOTE]
> Unter XCP-ng und vSphere schaltet das erste Backup die Änderungsverfolgung auf den Datenträgern der VMs ein. Solange
> sie an ist, lässt sich ein XCP-ng-Datenträger nicht auf anderen Speicher verschieben, während seine VM läuft (siehe
> [Änderungsverfolgung (CBT)](xcp-ng-pools.md#changed-block-tracking-cbt)). Unter Hyper-V macht jedes Backup aus seinem
> Checkpoint einen [Referenzpunkt](glossary.md#reference-point), von dem aus das nächste Backup nur die geänderten
> Blöcke liest.

## Einen Job sofort starten {#run-a-job-now}

Sie brauchen die Rolle Operator, global oder auf Objektgruppen, die jede VM des Jobs enthalten.

1. Öffnen Sie **Backup Jobs**.
2. Wählen Sie den Play-Knopf des Jobs (**Run now (incremental)**).

Die Session des Laufs öffnet sich. Der Lauf ist inkrementell. Sie können auch einen deaktivierten Job starten. Ein Job,
der schon wartet oder läuft, lässt sich nicht erneut starten.

Wählen Sie den Namen eines Jobs, um seinen letzten Lauf zu sehen: was er gesichert hat, was fehlschlug, und sein Log
(siehe [Eine Session lesen](history.md#read-a-session)). Ein Job, der noch nicht gelaufen ist, öffnet stattdessen
seine Einstellungen. Während ein Job läuft, öffnet auch sein Augen-Knopf (**Open running session**) die Session.
**Last result** und **Last run** zeigen, wie der letzte Lauf ausging; **History** listet jede Session mit ihrem Log
(siehe [History und Sessions](history.md)).

### Ein Active Full starten {#run-an-active-full}

Wählen Sie den Vorspul-Knopf des Jobs (**Run an active full**). Der Job liest jeden Datenträger vollständig
statt nur das, was sich geändert hat ([Active Full](glossary.md#active-full)). Nutzen Sie es, um eine Kette neu zu
beginnen, zum Beispiel nachdem ein Datenträger ausgefallen ist oder die Änderungsverfolgung zurückgesetzt wurde.

## Einen laufenden Job stoppen {#stop-a-running-job}

Sie brauchen die Rolle Operator.

1. Öffnen Sie die laufende Session: über den Augen-Knopf des Jobs oder unter **History**.
2. Wählen Sie **Stop**.

## Einen Job pausieren {#pause-a-job}

Sie brauchen die Rolle Operator, global oder auf Objektgruppen, die jede VM des Jobs enthalten.

Wählen Sie den Pause-Knopf des Jobs (**Disable**). Ein deaktivierter Job läuft nicht nach seinem Zeitplan, und auch
seine SQL-Server-Log- und Vollbackups pausieren. Die Liste markiert ihn mit **disabled**. Sie können ihn weiterhin von
Hand starten. Derselbe Knopf, jetzt **Enable**, startet den Zeitplan wieder.

## Einen Job ändern {#change-a-job}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Jobs**.
2. Wählen Sie den Stift-Knopf des Jobs (**Edit**) oder **Edit job** im Kopf einer seiner Sessions.
3. Ändern Sie die Einstellungen; die Schritte sind dieselben wie beim Anlegen des Jobs.
4. Wählen Sie im Schritt **Summary** **Save job**.

Was der Job sichert (VMs, Namespaces oder Computer), lässt sich nicht ändern. Benutzer ohne die Rolle Administrator
sehen einen Zahnrad-Knopf (**Settings**) statt **Edit**: Sie können die Einstellungen ansehen, aber nicht speichern.

## Einen Job löschen {#delete-a-job}

Sie brauchen die Rolle Administrator.

1. Wählen Sie den Papierkorb-Knopf des Jobs (**Delete**).
2. Bestätigen Sie mit **Delete**.

Ein laufender Job lässt sich nicht löschen; stoppen Sie ihn zuerst. Seine Restore-Points bleiben für Restores
verfügbar, und seine SQL-Server-Backups enden.

## Die Seite Backup Jobs {#the-backup-jobs-page}

**Backup Jobs** listet jeden Backup-Job mit dem, was er sichert, seinem Repository, seinem Zeitplan, dem letzten
Ergebnis, dem letzten und dem nächsten Lauf. Unter den Backup-Jobs folgen, sofern vorhanden:
- **SQL Server backups:** die Log-, Voll- und Systemdatenbank-Backups der VMs der Jobs, mit ihren nächsten Läufen;
- **Copy jobs:** siehe [Backup-Copy-Jobs](copy-jobs.md);
- **Tape jobs:** siehe [Tape](tape.md).

Mit einer Rolle nur auf Objektgruppen sehen Sie die Jobs, die VMs oder Computer Ihrer Gruppen sichern. Ein Job, der
auch VMs anderer Teams sichert, sagt das („and 2 more of other teams“); einen solchen Job können Sie nur mit der
globalen Rolle Operator starten oder pausieren.
