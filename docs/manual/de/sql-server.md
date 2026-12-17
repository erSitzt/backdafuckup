---
audience: [restore-operator, operator, administrator]
group: restore
order: 50
translated-from: e2cb502d0ea5
---
# SQL-Server-Datenbanken

backdafuckup sichert die SQL-Server-Datenbanken in Windows-VMs mit jedem Image-Backup und, wenn Sie es einschalten,
dazwischen ihre Transaktionslogs. Administratoren schalten die Backups ein, Operatoren verfolgen die Log-Ketten, und
Benutzer mit der Rolle Restore operator holen Datenbanken zurück: als neue Datenbank, über das Original, für eine Weile
bereitgestellt oder als Datei.

Sie brauchen:
- die Windows-VM mit Gastverarbeitung gesichert, mit dem backdafuckup-Agenten in der VM und laufendem Dienst SQL Server
  VSS Writer (siehe [Gast-Agenten](guest-agents.md));
- zum Wiederherstellen, Bereitstellen oder Exportieren: den Agenten in der Ziel-VM und ein Konto für SQL Server unter
  **Administration → Credentials** (siehe [Konten und Rechte](#accounts-and-rights));
- die Rolle Restore operator zum Wiederherstellen, global oder auf einer Objektgruppe, die sowohl die gesicherte VM als
  auch die Ziel-VM enthält.

Benutzer mit der Rolle SQL publisher stellen über die Seite **SQL Server** bereit und exportieren dort; ihre Schritte
stehen in [SQL-Server-Datenbanken bereitstellen](sql-publishing.md).

## Wie Datenbanken in die Backups kommen {#how-databases-get-into-the-backups}

- Mit jedem Image-Backup: Ein Job mit Gastverarbeitung erfasst die Datenbanken jeder Instanz im Restore-Point. Seine
  Restore-Points tragen unter **Restore → Backups & Restore** einen SQL-Chip. Mit der Methode **VSS for every VM**
  friert Windows die Datenbanken ein; mit **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs**
  macht SQL Server selbst einen [SQL-Server-Snapshot](glossary.md#sql-server-snapshot) von ihnen.
- Mit SQL-Server-Backups: Ein Job mit eingeschalteten **SQL Server backups (log chain)** sichert die Transaktionslogs
  alle paar Minuten, dazu Vollbackups der Datenbanken und der Systemdatenbanken. Datenbanken lassen sich dann auf jede
  Sekunde wiederherstellen (siehe [Auf einen Zeitpunkt wiederherstellen](#restore-to-a-point-in-time)).

**Restore → SQL Server** listet eine Datenbank, sobald sie im Katalog ist: nach dem ersten Image-Backup mit
Gastverarbeitung, das sie konsistent eingefroren hat, mit einer der beiden Methoden, oder nach dem ersten Lauf der
SQL-Server-Backups.

- Ein Restore-Point mit dem SQL-Server-Snapshot ist der Anfang einer Log-Kette: Log-Backups danach erreichen jede
  Sekunde bis zum letzten.
- Ein Restore-Point mit VSS stellt die Datenbank so wieder her und bereit, wie sie bei ihrem Snapshot war. Log-Backups
  lassen sich nicht darauf anwenden; ein Job mit Log-Backups macht stattdessen Vollbackups als ihren Anfang (siehe
  [Log-Backups einschalten](#turn-on-log-backups)).
- Absturzkonsistente Datenbanken und die Systemdatenbanken bleiben aus dem Katalog. Stellen Sie sie aus dem
  Restore-Point ([Aus einem Restore-Point wiederherstellen](#restore-from-a-restore-point)) oder aus einem Vollbackup
  wieder her.

## Log-Backups einschalten {#turn-on-log-backups}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Jobs** und wählen Sie den Stift-Knopf des Jobs (**Edit**).
2. Gehen Sie zum Schritt **Storage and processing**.
3. Öffnen Sie den Abschnitt **SQL Server backups (log chain)**.
4. Schalten Sie **Log, full and system database backups through the agent in the VMs** ein.
5. Wählen Sie das **SQL Server account**: ein Windows-Konto oder ein SQL-Server-Login, das auf den Instanzen
   `sysadmin` ist. Mit der Methode SQL-Server-Snapshot unter **Guest processing** wird das dort gewählte Konto verwendet.
6. Wählen Sie unter **Log backups** **Every**: 5, 15, 30 oder 60 Minuten oder **Longer (minutes)** bis 1440. Das
   Intervall ist das Maximum an Daten, das ein Restore verlieren kann. Die Läufe starten zu festen Zeiten ab Mitternacht
   in der Zeitzone des Jobs.
7. Wählen Sie unter **Full backups of the databases** den **Schedule** und die **Time (HH:mm)**.
8. Entscheiden Sie über **Also for databases whose base is the SQL Server snapshot of the image backup**. Ohne das gibt
   es Vollbackups nur für Datenbanken ohne den SQL-Server-Snapshot (SQL Server vor 2022 oder die Methode VSS).
9. Lassen Sie **Start a missing or broken log chain with a full backup at once** eingeschaltet.
10. Wählen Sie unter **System databases (master, msdb, model)**, wann ihre **Full backups** laufen.
11. Füllen Sie unter **Databases and files** optional **Leave out databases** und den
    **Folder in the VM for the backup files until they are sent** aus.
12. Wählen Sie **Save job**.

> [!IMPORTANT]
> Genau ein Werkzeug darf Log-Backups einer Datenbank machen. Schalten Sie die Log-Backups von Wartungsplänen, Ola
> Hallengren-Jobs und anderen Backup-Produkten aus, auch Optionen anderer Image-Backup-Produkte, die die Logs kürzen.
> Deren Vollbackups schaden nicht, solange sie copy-only sind.

Was gesichert wird:
- Datenbanken im Wiederherstellungsmodell FULL oder BULK_LOGGED bekommen Log-Backups.
- Datenbanken in SIMPLE werden vermerkt: Sie lassen sich nur auf die Zeitpunkte ihrer Vollbackups wiederherstellen.
- Ausgelassen werden: Datenbank-Snapshots, schreibgeschützte, Offline- und im Restore befindliche Datenbanken sowie
  Replikate von Verfügbarkeitsgruppen.

Wie weit Sie zurückgehen können: Das Zeitfenster einer VM für Point-in-Time-Restores ist das ihrer neuesten
Restore-Points (**Restore points to keep** des Jobs). Wöchentliche, monatliche und jährliche Restore-Points verlängern
es nicht, behalten aber die Datenbanken so, wie sie in ihrem Snapshot waren.

## Die Log-Ketten verfolgen {#watch-the-log-chains}

Öffnen Sie **Restore → SQL Server**. Die Seite **SQL Server databases** listet jede Datenbank mit ihrem
Wiederherstellungsmodell (**Recovery**), ihrer **Log chain**, ihrem **Last log backup** und **Last full backup** und dem
Zeitraum, in dem sie **Restorable** ist. Das Filterfeld findet eine VM, Instanz oder Datenbank.

![Die Seite SQL Server: jede Datenbank mit ihrem Wiederherstellungsmodell, ihrer Log-Kette, ihrem letzten Log- und Vollbackup und wie weit sie sich wiederherstellen lässt](images/sql-databases.png)

Die [Log-Kette](glossary.md#log-chain) ist eines von:

| Chip | Bedeutung |
|---|---|
| **intact** | Ein Vollbackup und seitdem eine ununterbrochene Kette von Log-Backups. |
| **no full backup** | Noch keine Basis. Der nächste Lauf macht ein Vollbackup, wenn eine fehlende Kette sofort mit einem beginnt. |
| **broken** | Eine Lücke. Fahren Sie mit der Maus über den Chip, um den Grund zu sehen: das Log-Backup eines anderen Werkzeugs (mit Zeit und Datei), ein Restore über die Datenbank oder ein Log-Backup, das das Repository nicht mehr hat. |
| **no log backups** | Die Datenbank ist im Wiederherstellungsmodell SIMPLE. Zurück auf FULL gestellt, macht der nächste Lauf ein Vollbackup, und die Kette ist wieder intakt. |
| **not checked yet** | Noch kein Lauf hat die Kette geprüft, zum Beispiel bei einer neuen Datenbank. |
| **restore points only** | Keine Log-Backups der Datenbank: Sie lässt sich zu den Zeitpunkten ihrer Restore-Points wiederherstellen und bereitstellen. |

Die Log-Backups eines Jobs laufen in einer Session pro Tag, benannt `SQL Server backups – <job> – <date>`, unter
**History**. Jeder Lauf ergänzt sie, und die Session zeigt das schlechteste Ergebnis des Tages. Sie warnt vor:
- dem Voll- oder Log-Backup eines anderen Werkzeugs (Copy-only-Backups zählen nicht);
- einem Wechsel von FULL zu SIMPLE;
- Log-Backups, die weiter als das doppelte Intervall auseinanderliegen, oder einem letzten, das älter ist;
- einem Agenten, der bei einem Lauf offline oder zu alt war oder während eines Laufs neu gestartet ist.

Solange der Backup-Server nicht läuft, laufen keine Log-Backups. Das Log wächst in der VM, die Kette bleibt intakt, und
der nächste Lauf holt auf und warnt, dass das Intervall verpasst wurde.

## Aus einem Restore-Point wiederherstellen {#restore-from-a-restore-point}

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point). Restore-Points mit Datenbanken tragen einen
   SQL-Chip.
2. Wählen Sie **Restore**, dann **SQL Server databases**. Die Seite öffnet den Restore-Point und liest seine
   SQL-Server-Konfiguration.
3. Wählen Sie im Baum links eine Datenbank. Die rechte Seite zeigt ihre Instanz, ihre Dateien mit ihren Größen und ihre
   Konsistenz.
4. Wählen Sie, was geschehen soll:
   - **Restore**: kopiert die Dateien in eine VM und fügt sie als neue Datenbank an oder über das Original
     ([Als neue Datenbank wiederherstellen](#restore-as-a-new-database),
     [Die ursprüngliche Datenbank überschreiben](#overwrite-the-original-database)).
   - **Publish**: fügt die Datenbank für eine Weile direkt aus dem Backup an, ohne zu kopieren
     ([Eine Datenbank bereitstellen](#publish-a-database)).
   - **Export files**: lädt die Datenbankdateien herunter
     ([Die Datenbankdateien exportieren](#export-the-database-files)).
   - **Export .bak**: macht daraus eine native SQL-Server-Backup-Datei
     ([Eine .bak-Datei exportieren](#export-a-bak-file)).

Eine Datenbank, die sich nicht wiederherstellen lässt, ist markiert; die Seite listet die Gründe. Eine absturzkonsistente
Datenbank bringt SQL Server beim Anfügen in Ordnung, wie nach einem Stromausfall. Wählen Sie im Baum eine Instanz, um
ihre Version, Edition, Ordner und ihren Dienst zu sehen.

Wählen Sie **Close**, wenn Sie fertig sind. Die Seite schließt sich auch nach einiger Zeit ohne Nutzung.

## Das Ziel wählen {#choose-the-target}

Wiederherstellen, Bereitstellen und Exportieren fragen nach denselben Dingen:

1. Wählen Sie die **Target VM**: eine VM, deren Agent SQL-Server-Datenbanken wiederherstellen oder bereitstellen kann.
   Die ursprüngliche VM ist vorgeschlagen.
2. Wählen Sie das **Account**: ein Windows-Konto oder ein SQL-Server-Login aus **Administration → Credentials**.
3. Wählen Sie **Connect**. Der Agent meldet sich mit dem Konto an und listet die Instanzen der VM.
4. Wählen Sie die **Instance**.

Meldungen unter den Feldern prüfen das Ziel: ob das Konto die nötigen Rechte hat, ob der Datenbankname frei ist, ob die
Version der Instanz die Datenbank aufnehmen kann, ob die Volumes Platz haben, und die Größengrenze von SQL Server
Express. Rote Meldungen müssen behoben sein, bevor Sie starten können.

## Als neue Datenbank wiederherstellen {#restore-as-a-new-database}

Die ursprüngliche Datenbank bleibt, wie sie ist.

1. Wählen Sie an der Datenbank **Restore**.
2. Wählen Sie **As a new database (the original stays as it is)**.
3. Wählen Sie das Ziel: [Das Ziel wählen](#choose-the-target).
4. Geben Sie den **Database name** ein. Er darf auf der Instanz nicht existieren; ist der ursprüngliche Name vergeben,
   wird `_restored` angehängt.
5. Wählen Sie, wohin die Dateien kommen: **The folders of the files in the backup**, **The instance's default folders**
   oder **Other folders** mit einem **Folder for the data files** und einem **Folder for the log files**. Die Tabelle
   darunter zeigt den neuen Pfad jeder Datei.
6. Wählen Sie **Restore**.

Der Agent schreibt die Dateien unter dem Namen der neuen Datenbank, prüft jede gegen das Backup und fügt sie an.
Vorhandene Dateien werden nie ersetzt: Existiert eine Datei mit diesem Namen, stoppt der Restore und löscht, was er
geschrieben hat.

## Die ursprüngliche Datenbank überschreiben {#overwrite-the-original-database}

> [!WARNING]
> Alles, was seit dem Restore-Point in die Datenbank geschrieben wurde, geht verloren. Für den Austausch geht die
> Datenbank offline: Offene Verbindungen werden getrennt und ihre Transaktionen zurückgerollt.

1. Wählen Sie an der Datenbank **Restore**.
2. Wählen Sie **Overwrite the original database in** *VM*. Ziel-VM, Instanz und Name stehen fest.
3. Wählen Sie ein **Account**, das `sysadmin` ist.
4. Wählen Sie **Connect**.
5. Prüfen Sie die Tabelle der Dateien: jede Datei der Datenbank, jetzt und im Backup.
6. Haken Sie optional **Keep the previous files** an: Sie bleiben als `*.bdfu-replaced` neben den Dateien der Datenbank.
7. Wählen Sie **Overwrite**.
8. Bestätigen Sie mit **Overwrite**.

Was geschieht:
1. Die wiederhergestellten Dateien werden neben die eigenen der Datenbank geschrieben und geprüft.
2. Die Datenbank geht offline, ihre Dateien werden gegen die wiederhergestellten ausgetauscht, und sie geht wieder
   online.
3. Die vorherigen Dateien werden gelöscht, außer Sie haben sie behalten.

Die Datenbank selbst wird nie gelöscht: Ihr Besitzer, ihre Benutzer und Einstellungen bleiben. Kommt sie mit den
wiederhergestellten Dateien nicht online, bekommt sie ihre eigenen Dateien zurück und geht wieder online.

Das Überschreiben funktioniert nur:
- für die ursprüngliche Datenbank: dieselbe VM, Instanz und derselbe Name, von denen das Backup stammt;
- wenn die Datenbank genau die Dateien hat, die das Backup hat. Wurden seitdem Dateien hinzugefügt, entfernt oder
  verschoben, stellen Sie sie stattdessen als neue Datenbank wieder her;
- mit einem Konto, das `sysadmin` ist, und mit Platz für die Datenbank ein zweites Mal, bis die vorherigen Dateien
  gelöscht sind;
- nicht für Systemdatenbanken, Datenbank-Snapshots oder Datenbanken, die welche haben, gespiegelte oder replizierte
  Datenbanken, Verfügbarkeitsgruppen und Datenbanken mit FILESTREAM- oder Volltext-Dateien.

## Eine Datenbank bereitstellen {#publish-a-database}

Das Bereitstellen fügt eine Datenbank direkt aus dem Backup an eine Instanz an, zum Beispiel um Tabellen oder Zeilen
aus ihr zu holen. Nichts wird kopiert. Änderungen gehen in ein temporäres Overlay in der Ziel-VM und werden verworfen,
wenn Sie die Bereitstellung beenden.

1. Wählen Sie an der Datenbank **Publish**.
2. Wählen Sie das Ziel: [Das Ziel wählen](#choose-the-target).
3. Prüfen Sie den **Database name**. Ist der ursprüngliche Name auf der Instanz vergeben, wird `_published` angehängt.
4. Wählen Sie **Unpublish automatically after**: 1, 2, 4, 8, 24 oder 72 Stunden.
5. Wählen Sie **Publish**.

Die Session-Seite öffnet sich. Wenn die Datenbank angefügt ist, verbinden Sie sich wie gewohnt mit der Instanz. Um sie
früher zu entfernen, wählen Sie **Unpublish** auf der Session-Seite oder unter **My publishes** auf
**Restore → SQL Server**.

Solange eine Datenbank bereitgestellt ist, erledigt der Agent in dieser VM keine anderen Restore-Aufgaben; Restores in
diese VM warten.

## Die Datenbankdateien exportieren {#export-the-database-files}

**Export files** lädt eine ZIP-Datei mit den Dateien der Datenbank herunter, so wie sie im Backup sind, die primäre
Datendatei zuerst, dazu ein Skript `<name>-attach.sql`, das sie an eine Instanz anfügt. Dabei ist kein Agent beteiligt.

## Eine .bak-Datei exportieren {#export-a-bak-file}

**Export .bak** macht ein natives SQL-Server-Backup der Datenbank, so wie sie im Restore-Point ist, um sie überall mit
`RESTORE DATABASE` wiederherzustellen.

1. Wählen Sie an der Datenbank **Export .bak**.
2. Wählen Sie die **Target VM**. Die ursprüngliche VM geht auch.
3. Wählen Sie ein **Account**, das `sysadmin` ist.
4. Wählen Sie **Connect**.
5. Wählen Sie die **Instance**: eine mit derselben oder einer neueren SQL-Server-Version.
6. Geben Sie optional einen **Folder for the .bak** ein. Leer: der Backup-Ordner der Instanz. Der Dienst von SQL Server
   muss dort schreiben können.
7. Lassen Sie **Also keep it on the backup server for 24 hours to download** eingeschaltet, um sie später
   herunterzuladen.
8. Wählen Sie **Export**.

Die Datenbank wird auf dieser Instanz bereitgestellt, copy-only mit Prüfsummen gesichert, geprüft und die
Bereitstellung wieder beendet. Wenn die Session fertig ist, lädt **Download .bak** auf der Session-Seite die Datei
24 Stunden lang herunter.

Was in der Datei ist:
- Sie ist nach der Datenbank und dem Zeitpunkt des Restore-Points benannt und ersetzt nie eine vorhandene Datei.
- Sie ist ein Copy-only-Vollbackup, das auf der von Ihnen gewählten Instanz gemacht wurde. Eine neuere Instanz
  aktualisiert die Datenbank: Die .bak-Datei lässt sich dann nur auf dieser Version oder neueren wiederherstellen.
- Darin hat die Datenbank den Namen, den sie auf dieser Instanz hatte: `<name>_bdfu_export`, wenn ihr eigener Name dort
  vergeben war.
- Ihre Dateien haben die Pfade der temporären Bereitstellung. Geben Sie beim Wiederherstellen neue Pfade an, mit
  `WITH MOVE` oder in SQL Server Management Studio mit "Relocate all files to folder" auf der Seite "Files".

```sql
RESTORE FILELISTONLY FROM DISK = N'D:\Backup\shop.bak';
RESTORE DATABASE [shop] FROM DISK = N'D:\Backup\shop.bak'
  WITH MOVE N'shop' TO N'D:\SQL\shop.mdf', MOVE N'shop_log' TO N'L:\Log\shop_log.ldf';
```

## Auf einen Zeitpunkt wiederherstellen {#restore-to-a-point-in-time}

Jede Sekunde zwischen Backups braucht Log-Backups ([Log-Backups einschalten](#turn-on-log-backups)). Ohne sie bietet
die Seite die Zeitpunkte der Restore-Points der Datenbank an.

![Die Seite einer Datenbank: der wiederherstellbare Zeitraum in Grün, der Schieberegler für den Zeitpunkt und was ein Restore anwenden würde](images/sql-database.png)

1. Öffnen Sie **Restore → SQL Server**.
2. Wählen Sie die Datenbank.
3. Sehen Sie sich unter **Restore to a point in time** die Zeitleiste an: Grün ist wiederherstellbar, Orange ist nicht
   abgedeckt, dunkle Markierungen sind Restore-Points und Vollbackups (hoch) und die Enden von Log-Backups (kurz), und
   Rot ist der gewählte Zeitpunkt.
4. Wählen Sie den Zeitpunkt. Zuerst ist der späteste gewählt. Ziehen Sie den Schieberegler, nutzen Sie die Knöpfe für
   den ältesten Zeitpunkt, das vorherige Backup, das nächste Backup und den spätesten Zeitpunkt, oder geben Sie die
   **Exact time** ein und wählen Sie **Use**.
5. Lesen Sie die Zeile darunter: welchen Restore-Point oder welches Vollbackup und wie viele Log-Backups der Restore
   verwendet und welchen Stand er erreicht.
6. Wählen Sie **Restore as a new database**, **Overwrite the original**, **Publish** oder **Export .bak**.
7. Füllen Sie den Dialog wie oben beschrieben aus und starten Sie ihn.

Beachten Sie:
- Zeiten sind in der lokalen Zeit Ihres Browsers.
- Ein Zeitpunkt in einer Lücke springt zum nächsten wiederherstellbaren Zeitpunkt, und eine Meldung sagt das.
- **Overwrite the original** macht zuerst ein letztes Log-Backup der Datenbank, wenn ihr Job ihre Logs sichert, sodass
  alles bis zum Austausch wiederherstellbar bleibt. Danach beginnt die Log-Kette neu, und der nächste Lauf macht ein
  Vollbackup.
- **Publish** und **Export .bak** brauchen einen Restore-Point als Basis: einen Zeitpunkt, der von einem Restore-Point
  mit dem SQL-Server-Snapshot und seinen Log-Backups abgedeckt ist, oder den Zeitpunkt eines Restore-Points mit VSS.
  Für einen Zeitpunkt, der von einem Vollbackup ausgeht, sind sie ausgegraut, und ihr Tooltip nennt die Zeitpunkte, die
  Sie bereitstellen können; oder stellen Sie als neue Datenbank wieder her.
- **Export .bak** enthält den Restore-Point ohne die Log-Backups danach und wird 24 Stunden lang zum Download auf dem
  Backup-Server behalten.

## Ein Vollbackup herunterladen {#download-a-full-backup}

Die Seite einer Datenbank listet unter **Full backups (.bak)** die Vollbackups, die der Agent gemacht hat, die neuesten
zuerst. **Download** lädt eines direkt aus dem Repository herunter. Stellen Sie es überall mit
`RESTORE DATABASE … FROM DISK = N'…' WITH MOVE …` wieder her; `RESTORE FILELISTONLY` listet die Dateien.

Die Systemdatenbanken `master`, `msdb` und `model` werden so wiederhergestellt, von Hand (`master` im
Einzelbenutzermodus).

## Konten und Rechte {#accounts-and-rights}

- Das Konto ist ein Windows-Konto (`.\name` für ein lokales Konto funktioniert) oder ein SQL-Server-Login, gespeichert
  unter **Administration → Credentials**. Der Agent speichert es nie.
- Bereitstellen und als neue Datenbank wiederherstellen brauchen `dbcreator` oder `sysadmin`. Überschreiben und
  .bak-Export brauchen `sysadmin`.
- Nur mit `dbcreator` fügt das Konto die Datenbank an, kann sie danach aber nicht öffnen. Ein sysadmin überträgt sie dem
  Konto mit `ALTER AUTHORIZATION ON DATABASE::[name] TO [account]`; der Dialog und das Session-Log sagen das.

## Was das Anfügen ändert {#what-an-attach-changes}

Wenn eine Datenbank bereitgestellt oder als neue Datenbank wiederhergestellt wird:
- Das Konto, das sie anfügt, wird ihr Besitzer.
- TRUSTWORTHY und Service Broker sind aus.
- Datenbankbenutzer, deren Login auf der Zielinstanz nicht existiert, werden im Session-Log aufgeführt, mit dem
  `ALTER USER … WITH LOGIN`, das sie repariert.

## Wenn etwas unterbrochen wird {#if-something-is-interrupted}

- Der Agent startet neu (Neustart des Dienstes, Absturz, Neustart der VM): Der Server beendet sofort, was der Agent
  gerade tat. Die Dateien, die ein Restore geschrieben hat, werden gelöscht, wenn der Agent zurück ist; ein
  unterbrochenes Überschreiben legt die eigenen Dateien der Datenbank zurück. Die Session sagt, was passiert ist.
- Der Backup-Server startet neu: Bereitstellungen und Exporte enden, und der Agent entfernt, was er eingerichtet hat.
  Eine Restore-Session schlägt fehl, mit einer Zusammenfassung, die die Dateien nennt, die sie gerade schrieb, und was
  zu prüfen ist.
- Stoppen: Ein Anfügen, ein Überschreiben oder das Backup eines Exports lässt sich nicht mittendrin stoppen. Ein Stopp
  lässt es zu Ende laufen; die Session zeigt dann das tatsächliche Ergebnis.

## Grenzen {#limits}

- Systemdatenbanken werden hier nicht wiederhergestellt: Stellen Sie sie mit der VM oder aus ihren Vollbackups wieder
  her.
- In-Memory-OLTP- und FILESTREAM-Datenbanken lassen sich noch nicht wiederherstellen.
- Log-Backups: keine differenziellen Backups, keine Verfügbarkeitsgruppen oder Failover-Cluster-Instanzen.
