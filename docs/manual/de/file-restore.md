---
audience: [restore-operator]
group: restore
order: 40
translated-from: 50a2d4877f2e
---
# Dateien und Ordner

Dieses Kapitel ist für Benutzer mit der Rolle Restore operator, die einzelne Dateien und Ordner aus einem Restore-Point
einer VM oder eines Computers zurückholen: als Download, auf eine Netzwerkfreigabe oder zurück in die Maschine.

Sie brauchen die Rolle Restore operator. Als Restore operator auf einer Objektgruppe können Sie Dateien herunterladen und
sie über den Gast-Agenten zurück in eine VM oder einen Computer der Gruppe wiederherstellen; Freigaben und SSH brauchen
die globale Rolle.

Für einen Restore auf eine Freigabe oder über SSH brauchen Sie außerdem ein Konto unter
**Administration → Credentials**, das ein Administrator anlegt (siehe [Zugangsdaten](credentials.md)).

## Einen Restore-Point öffnen {#open-a-restore-point}

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) und wählen Sie **Restore**.
2. Wählen Sie **Files and folders**. Die Seite **Restore Files** öffnet den Restore-Point. Das dauert einen Moment: Der
   Server liest die Partitionen und Dateisysteme.
3. Wählen Sie links ein Volume. Die Liste rechts zeigt seinen Inhalt.
4. Wählen Sie einen Ordner in der Liste oder im Baum, um ihn zu öffnen. Der Pfeil und der Pfad über der Liste führen
   wieder nach oben.

Ein langer Ordner zeigt seine ersten Einträge; **Show more** lädt die nächsten.

Dafür wird nichts eingehängt oder gestartet, und das Backup wird nie verändert. Laufwerksbuchstaben und Einhängepunkte
kommen aus dem Backup selbst, auch bei Restore-Points, die ohne den Agenten entstanden sind.

> [!NOTE]
> In einem [absturzkonsistenten](glossary.md#crash-consistent) Restore-Point können die neuesten Änderungen vor dem
> Snapshot fehlen. Der Browser zeigt einen Hinweis.

## Was der Browser lesen kann {#what-the-browser-can-read}

- Dateisysteme: NTFS, FAT, ext2, ext3, ext4 und XFS, auf MBR- und GPT-Partitionen und auf linearen LVM-Volumes, auch
  über mehrere Datenträger hinweg.
- Nicht lesbar: BitLocker- und LUKS-Volumes von VMs, ReFS, Btrfs, Storage Spaces, dynamische Datenträger sowie Striped-
  oder Thin-LVM-Volumes. Der Browser listet ein solches Volume ausgegraut; fahren Sie mit der Maus darüber, um den Grund
  zu sehen.
- Computer: BitLocker-Volumes eines physischen Computers sind lesbar, da der Agent sie über das entsperrte Volume
  sichert. Ein Ordner-Backup eines Computers zeigt jedes gesicherte Volume als sein Laufwerk, zum Beispiel `C:\`.

## Geänderte Dateien {#changed-files}

Für ein Volume, das Datei für Datei gelesen wird (das Ordner-Backup eines Computers, ein Kubernetes-Volume), listet
**Changed files** die Dateien, deren Inhalt sich vom vorherigen Restore-Point desselben Jobs unterscheidet: neue,
geänderte und entfernte, mit ihrer Anzahl. Wählen Sie eine neue oder geänderte Datei, um ihren Ordner mit der
angehakten Datei zu öffnen. Eine Datei, deren Zeitstempel sich geändert haben, ihr Inhalt aber nicht, wird nicht
gelistet. Die Liste wird beim Öffnen aus den beiden Restore-Points ermittelt; zusätzlich wird nichts gespeichert.

## Dateien, die zusammengehören {#files-that-belong-together}

Manche Dateien sind nur mit anderen daneben vollständig. Wenn Sie eine davon anhaken, bietet der Browser an, die anderen
aus demselben Ordner hinzuzufügen:
- ein Registry-Hive (`NTUSER.DAT`, `UsrClass.dat`): seine `.LOG1`- und `.LOG2`-Dateien und seine Transaktionsdateien
  (`{…}.TM.blf`, `….regtrans-ms`);
- eine SQLite-Datenbank: ihre Dateien `-wal`, `-shm` und `-journal`.

Ohne sie wiederhergestellt, können der Datei ihre neuesten Änderungen fehlen. Wählen Sie **Add them**, um sie ebenfalls
anzuhaken.

## Dateien herunterladen {#download-files}

1. Haken Sie die gewünschten Dateien und Ordner an.
2. Wählen Sie für eine Datei **Download**. Für mehrere oder für Ordner wählen Sie **Download ZIP**.

Eine Datei wird so heruntergeladen, wie sie ist. Mehrere Dateien oder Ordner kommen als eine ZIP-Datei:
- Sie behält Änderungszeiten, die Windows-Attribute Schreibgeschützt, Versteckt und System sowie Unix-Berechtigungen.
  Dateien über 4 GiB funktionieren.
- Symbolische Links, Junctions, Sonderdateien und Dateien, deren Inhalt sich nicht korrekt lesen lässt (dedupliziert,
  mit EFS verschlüsselt, Cloud-Platzhalter), werden ausgelassen. Die ZIP-Datei listet sie mit dem Grund in
  `_backdafuckup-skipped.txt`.
- Namen, die beim Entpacken den Zielordner verlassen könnten, bekommen `_` statt des gefährlichen Teils.

Lässt sich eine Datei mitten im Download nicht lesen, bricht der Download ab und wird als fehlgeschlagen gemeldet, statt
eine verkürzte Datei zu speichern. Das Session-Log nennt die Datei.

## Dateien auf eine Netzwerkfreigabe kopieren {#copy-files-to-a-network-share}

1. Haken Sie die Dateien und Ordner an.
2. Wählen Sie **Restore…**.
3. Wählen Sie **Copy to a network share (SMB)**.
4. Geben Sie den **Folder on the share** ein, zum Beispiel `\\fs01.example.com\restore\alice`. Fehlende Ordner werden
   angelegt, und die gewählten Einträge kommen direkt in diesen Ordner.
5. Wählen Sie das **Account for the share**: Windows-Zugangsdaten (`DOMAIN\user`) mit Schreibzugriff auf den Ordner.
6. Wählen Sie **Replace existing files** oder **Keep existing files and restore as RESTORED-\<name\>**.
7. Wählen Sie **Restore**.

Eine Meldung bestätigt den Start; **Show session** öffnet seinen Fortschritt.

Was Sie wissen sollten:
- Der Backup-Server verbindet sich selbst mit der Freigabe, auf Port 445 (SMB 2 oder 3).
- Mit **Keep existing files and restore as RESTORED-\<name\>** wird eine Datei, deren Name schon existiert, als
  `RESTORED-<name>` geschrieben, dann als `RESTORED-<name> (2)`. Ordner werden in beiden Modi zusammengeführt.
- Erhalten bleiben: der Inhalt, die Änderungs- und Zugriffszeiten, die Erstellungszeit von Windows-Dateien und die
  Attribute Schreibgeschützt, Versteckt, System und Archiv.
- Nicht erhalten bleiben: Berechtigungen, Besitzer, alternative Datenströme und Linux-Berechtigungsbits. Hardlinks
  werden zu getrennten Kopien.
- Ausgelassen und gemeldet werden: Links, Sonderdateien, Dateien, deren Inhalt sich nicht korrekt lesen lässt, und
  Linux-Namen, die Windows nicht erlaubt.
- Jede Datei wird unter einem temporären Namen geschrieben und umbenannt, wenn sie vollständig ist. Eine
  fehlgeschlagene Datei hinterlässt nie eine halbe Datei.
- Durch einen Link oder eine Junction auf der Freigabe wird nie hindurchgeschrieben.

DFS-Namespaces: Ein Pfad wie `\\corp.example\dfs\Exchange` funktioniert. Der Server fragt einen Domain Controller und
die Namespace-Server, wohin der Link zeigt, und stellt direkt auf diese Freigabe wieder her; das Session-Log zeigt jeden
Schritt. Verwenden Sie den vollständigen DNS-Namen der Domäne: Ein Kurzname wie `\\corp\dfs` wird auf einem
Linux-Backup-Server nicht aufgelöst.

## Dateien in eine Windows-VM oder einen Windows-Computer wiederherstellen {#restore-files-into-a-windows-vm-or-computer}

Die Dateien gehen über den Gast-Agenten in der VM oder auf dem Computer des Restore-Points zurück.

1. Haken Sie die Dateien und Ordner an.
2. Wählen Sie **Restore…**.
3. Wählen Sie **Back into the VM** (die Option endet mit "(guest agent)"). Eine Zeile darunter sagt, ob der Agent online
   ist.
4. Wählen Sie **Original location** (der Ordner, aus dem die Dateien kamen) oder **Another folder in the VM** und geben
   Sie den **Folder in the VM** ein, zum Beispiel `D:\Restore`.
5. Entscheiden Sie über **Restore owner and permissions from the backup**. Die Option
   ist für den ursprünglichen Ort an und für einen anderen Ordner aus, wo lokale Konten und Vererbung nicht passen
   könnten.
6. Wählen Sie **Replace existing files** oder **Keep existing files and restore as RESTORED-\<name\>**.
7. Wählen Sie **Restore**.

Was Sie wissen sollten:
- Der Agent muss online und aktuell genug sein, um Dateien wiederherzustellen; er aktualisiert sich nach einem
  Server-Update selbst. Ist er offline, starten Sie die VM oder laden Sie die Dateien stattdessen herunter.
- **Original location** steht für ein Volume, das im Backup keinen Laufwerksbuchstaben hatte, nicht zur Verfügung.
- Jede Datei wird unter einem temporären Namen neben ihrem Ziel geschrieben und ersetzt die alte Datei erst, wenn sie
  vollständig ist. Der Server prüft jede geschriebene Datei gegen das, was er gesendet hat.
- Dateien, die in der VM in Gebrauch sind, schlagen einzeln fehl und werden gelistet; der Rest läuft weiter.
- Der Agent schreibt nie durch Links oder Junctions, nie in seinen eigenen Ordner und nie außerhalb des gewählten Orts.
  Nur lokale feste Volumes werden angenommen.
- Symbolische Links und Junctions aus dem Backup, alternative Datenströme und das Sparse-Flag werden noch nicht
  wiederhergestellt. Hardlinks werden zu getrennten Kopien.
- Die Überwachungsliste (SACL) von Dateien wird nicht wiederhergestellt.

## Dateien per SSH in eine Linux-VM wiederherstellen {#restore-files-into-a-linux-vm-over-ssh}

Sie brauchen die globale Rolle Restore operator und Linux-Zugangsdaten: `root` oder ein Konto, das `sudo` verwenden darf
(mit seinem sudo-Passwort in den Zugangsdaten, wenn sudo danach fragt).

1. Haken Sie die Dateien und Ordner an.
2. Wählen Sie **Restore…**.
3. Wählen Sie **Back into the VM** (die Option endet mit "(SSH)").
4. Lassen Sie **Address of the VM** leer, um die Adressen zu verwenden, die die Gasttools melden, oder geben Sie eine
   ein. Prüfen Sie den **SSH port**.
5. Wählen Sie das **Linux account**.
6. Wählen Sie **Original location** (der Einhängepunkt aus dem Backup plus der Ordner) oder **Another folder in the VM**
   und geben Sie den **Folder in the VM** ein, zum Beispiel `/srv/restore`.
7. Entscheiden Sie über **Restore owner and group from the backup**.
8. Wählen Sie **Replace existing files** oder **Keep existing files and restore as RESTORED-\<name\>**.
9. Wählen Sie **Restore**.

Was Sie wissen sollten:
- Die Dateien werden zuerst in einen Ordner unter `/var/tmp` in der VM hochgeladen. Die Auswahl muss dort hineinpassen;
  der freie Platz wird vorher geprüft.
- Dann werden sie als root an ihren Platz gebracht, jede ersetzt die alte erst, wenn sie vollständig ist, mit Modus,
  Zeiten, Besitzer und Gruppe, dem SELinux-Label, wo SELinux an ist, und symbolischen Links. Der Upload-Ordner wird am
  Ende entfernt.
- **Original location** steht für ein Volume ohne Eintrag in der `/etc/fstab` des Backups nicht zur Verfügung.
- Nichts wird durch einen symbolischen Link auf dem Ziel oder außerhalb des gewählten Orts geschrieben.
- ACLs, erweiterte Attribute und File Capabilities werden nicht wiederhergestellt. Hardlinks werden zu getrennten
  Kopien.

> [!NOTE]
> Die erste Verbindung vertraut dem SSH-Hostschlüssel der VM. Spätere Verbindungen müssen denselben Schlüssel vorlegen,
> sonst schlagen sie fehl und zeigen beide Fingerprints. Nachdem Sie eine VM neu installiert haben, entfernt ein
> Administrator ihren alten Schlüssel unter **Administration → Credentials**, **Known SSH hosts**.

## Dateien von Kubernetes-Volumes {#files-of-kubernetes-volumes}

Für einen Restore-Point eines Kubernetes-Namespaces bietet das Menü **Files and folders of a PVC**. Der Browser
funktioniert genauso, und die Dateien können zurück in einen PVC gehen. Siehe
[Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md).

## Einen Restore verfolgen {#follow-a-restore}

Jeder Restore ist eine Session der Art File restore unter **History**, mit seinem Fortschritt und einer Zeile pro
Problem.
- Er endet mit einer Warnung, wenn etwas ausgelassen wurde.
- Er stoppt vorzeitig, wenn die Verbindung zur Freigabe verloren geht, oder nach vielen Fehlern hintereinander, zum
  Beispiel wenn die Freigabe voll ist.
- **Stop** behält, was bis dahin wiederhergestellt wurde. Bei einem Restore in eine Windows-VM schreibt der Agent zuerst
  die aktuelle Datei fertig.
- Ein Restore nutzt seine eigene Kopie des Restore-Points, er läuft also weiter, wenn Sie den Browser schließen.
- Nur wenige Datei-Restores laufen gleichzeitig; die [Konfigurationsreferenz](configuration.md) nennt die Zahl.

## Den Browser schließen {#close-the-browser}

Wählen Sie **Close**, wenn Sie fertig sind, oder verlassen Sie die Seite. Der Browser schließt sich auch nach
30 Minuten ohne Nutzung (Voreinstellung) und wenn der Backup-Dienst neu startet. Nur wenige Browser können gleichzeitig
offen sein.

Solange ein Browser offen ist, wird sein Restore-Point nicht gelöscht, und sein Repository lässt sich nicht entfernen.

Jeder geöffnete Browser ist eine Session der Art File browser unter **History**. Ihr Log zeigt, wer welchen
Restore-Point geöffnet hat, jeden Download und jeden daraus gestarteten Restore. **Stop** an dieser Session schließt den
Browser.
