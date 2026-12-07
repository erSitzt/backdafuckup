---
audience: [sql-publisher]
group: sql-publishing
order: 10
translated-from: 253e559ad93a
---
# SQL-Server-Datenbanken bereitstellen

Dieses Kapitel ist für SQL publisher, zum Beispiel Entwickler, die eine Datenbank so auf einer Testinstanz brauchen, wie
sie zu einem bestimmten Zeitpunkt war. Sie stellen eine Datenbank aus ihrem Backup für einige Stunden auf einer Instanz
Ihrer Objektgruppe [bereit](glossary.md#publish), arbeiten damit und beenden die Bereitstellung wieder. Nichts wird
kopiert, und Ihre Änderungen werden verworfen, wenn Sie die Bereitstellung beenden. Sie können eine Datenbank auch als
.bak-Datei exportieren und Vollbackups herunterladen. Nichts, was Sie tun, ändert eine Produktionsdatenbank.

Sie brauchen:
- die Rolle SQL publisher auf einer Objektgruppe. Ein Administrator gibt sie Ihnen, oder Sie bekommen sie über Ihre
  Anmeldung (siehe [Benutzer, Rollen und Anmeldung](users-and-roles.md)). Die Gruppe enthält die VMs oder
  SQL-Server-Instanzen, auf denen Sie bereitstellen dürfen.
- den backdafuckup-Agenten in diesen VMs (ein Administrator installiert ihn);
- ein Konto für SQL Server in der Liste der Konten, mit `dbcreator` oder `sysadmin` auf der Zielinstanz. Ein
  Administrator fügt es unter **Administration → Credentials** hinzu; Sie sehen nur seinen Namen.

Restore operator können ebenfalls bereitstellen und exportieren; sie finden dieselben Knöpfe, wenn sie Datenbanken
wiederherstellen (siehe [SQL-Server-Datenbanken](sql-server.md)).

## Was Sie sehen {#what-you-see}

Ist SQL publisher Ihre einzige Rolle, zeigt das Menü **SQL Server**, **API Tokens**, **Help** und **About**, und die
Startseite ist **SQL Server databases**. Sie sehen jede Datenbank des Katalogs mit allen ihren Backups und Ihre eigenen
Sessions.

Eine Datenbank ist im Katalog, sobald ihre VM mit Gastverarbeitung (VSS oder dem
[SQL-Server-Snapshot](glossary.md#sql-server-snapshot)) gesichert wurde oder sobald ihr Job ihre Transaktionslogs
sichert. Fehlt eine Datenbank, die Sie brauchen, fragen Sie einen Administrator.

## Eine Datenbank bereitstellen {#publish-a-database}

1. Öffnen Sie **SQL Server**.
2. Suchen Sie die Datenbank: Geben Sie einen Teil des VM-, Instanz- oder Datenbanknamens in
   **Filter (VM, instance, database)** ein.
3. Wählen Sie die Zeile der Datenbank. Ihre Seite öffnet sich.
4. Wählen Sie unter **Restore to a point in time** den Zeitpunkt, den die Datenbank haben soll. Zuerst ist der neueste
   gewählt. Ziehen Sie den Schieberegler, nutzen Sie die Knöpfe neben dem gewählten Zeitpunkt, oder geben Sie die
   **Exact time** ein und wählen Sie **Use**.
5. Wählen Sie **Publish**.
6. Wählen Sie die **Target VM**. Die Liste zeigt die VMs Ihrer Gruppen, deren Agent bereitstellen kann.
7. Wählen Sie unter **Account** das Konto.
8. Wählen Sie **Connect**. Der Agent meldet sich mit dem Konto an und listet die Instanzen, die Sie verwenden dürfen.
9. Wählen Sie die **Instance**.
10. Prüfen Sie den **Database name**. Er darf auf der Instanz nicht existieren; an den ursprünglichen Namen wird
    `_published` angehängt.
11. Wählen Sie **Unpublish automatically after**: 1, 2, 4, 8, 24 oder 72 Stunden.
12. Lesen Sie die Meldungen unter den Feldern. Rote müssen behoben sein, bevor Sie bereitstellen können.
13. Wählen Sie **Publish**.

Die Seite der Session öffnet sich. Sobald die Datenbank angehängt ist, verbinden Sie sich wie gewohnt mit SQL Server
Management Studio oder Ihrer Anwendung mit der Instanz und öffnen die Datenbank unter dem Namen, den Sie gewählt haben.
Der Dialog hat den Host und seine Adresse genannt.

> [!TIP]
> Ist **Publish** ausgegraut, geht der gewählte Zeitpunkt von einem Vollbackup aus, nicht von einem Backup der VM.
> Zeigen Sie mit der Maus auf den Knopf: Er nennt die Zeitpunkte, zu denen Sie bereitstellen können. Wählen Sie dort
> einen Zeitpunkt; die Knöpfe neben dem gewählten Zeitpunkt springen von Backup zu Backup.

## Mit der bereitgestellten Datenbank arbeiten {#work-with-the-published-database}

- Sie können die Datenbank lesen und ändern. Änderungen gehen in ein temporäres Overlay in der VM und werden verworfen,
  wenn die Bereitstellung endet. Das Backup wird nie geändert.
- Das Konto, das die Datenbank angehängt hat, ist ihr Besitzer. TRUSTWORTHY und Service Broker sind aus.
- Mit einem Konto, das nur `dbcreator` hat, wird die Datenbank angehängt, aber das Konto kann sie nicht öffnen. Das
  Session-Log nennt das `ALTER AUTHORIZATION`, das ein sysadmin ausführt, um sie dem Konto zu geben; oder stellen Sie
  mit einem Konto bereit, das `sysadmin` ist.
- Datenbankbenutzer, deren Login auf der Instanz nicht existiert, listet das Session-Log mit dem
  `ALTER USER … WITH LOGIN`, das sie korrigiert.
- Solange die Datenbank bereitgestellt ist, macht der Agent in dieser VM keine andere Restore-Arbeit.

## Bereitstellung beenden {#unpublish}

1. Öffnen Sie **SQL Server**. **My publishes** oben listet Ihre Datenbanken, die gerade angehängt sind.
2. Wählen Sie **Unpublish** in der Zeile der Datenbank.

Sie können **Unpublish** auch auf der Seite der Session wählen. Wenn die gewählte Zeit abläuft, wird die Bereitstellung
automatisch beendet. Das Beenden der Bereitstellung entfernt die Datenbank von der Instanz und die Volumes des Backups
aus der VM; Änderungen an der Datenbank sind dann weg.

## Eine .bak-Datei exportieren {#export-a-bak-file}

Eine .bak-Datei ist ein natives SQL-Server-Backup der Datenbank. Stellen Sie es überall mit `RESTORE DATABASE` wieder
her.

1. Öffnen Sie **SQL Server**.
2. Wählen Sie die Zeile der Datenbank.
3. Wählen Sie unter **Restore to a point in time** den Zeitpunkt. Die Datei enthält den Stand des Backups, von dem der
   gewählte Zeitpunkt ausgeht, ohne die Log-Backups danach.
4. Wählen Sie **Export .bak**.
5. Wählen Sie die **Target VM**.
6. Wählen Sie unter **Account** ein Konto, das `sysadmin` ist.
7. Wählen Sie **Connect**.
8. Wählen Sie die **Instance**: eine derselben oder einer neueren SQL-Server-Version.
9. Wählen Sie **Export**.
10. Warten Sie auf der Seite der Session, bis die Session fertig ist. Die Datenbank wird dort kurz bereitgestellt,
    gesichert, geprüft, und die Bereitstellung wird wieder beendet.
11. Wählen Sie **Download .bak**.

Die Datei bleibt 24 Stunden auf dem Backup-Server. Wenn Sie sie wiederherstellen:
- Geben Sie der Datenbank ihren Namen und neue Dateipfade: Die Dateien darin haben die Pfade der temporären
  Bereitstellung. `RESTORE FILELISTONLY` listet sie; verwenden Sie `WITH MOVE` oder „Relocate all files to folder“ in
  SQL Server Management Studio.
- Darin heißt die Datenbank `<name>_bdfu_export`, wenn die gewählte Instanz schon eine Datenbank dieses Namens hatte.
- Eine neuere Instanz aktualisiert die Datenbank: Die .bak lässt sich dann nur auf dieser Version oder neueren
  wiederherstellen.

## Ein Vollbackup herunterladen {#download-a-full-backup}

Die Seite einer Datenbank listet unter **Full backups (.bak)** die Vollbackups, die der Agent gemacht hat. Wählen Sie
**Download**, um eines direkt aus dem Backup zu holen.

## Was Sie nicht tun können {#what-you-cannot-do}

- Eine Datenbank wiederherstellen oder eine überschreiben: Diese Knöpfe sind für Sie ausgegraut.
- Auf einer Instanz außerhalb Ihrer Gruppen bereitstellen. Die Meldung nennt Ihre Gruppen.
- Sessions anderer Personen stoppen.
- Dateien eines Backups durchsuchen.

Wenn eine VM oder Instanz, die Sie brauchen, nicht angeboten wird, bitten Sie einen Administrator, sie unter
**Administration → Users & Roles**, **Object groups**, Ihrer Gruppe hinzuzufügen.

Jede Bereitstellung, jeder Export und jeder Download wird im Audit-Log aufgezeichnet.
