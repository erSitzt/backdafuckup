---
audience: [administrator]
group: administration
order: 10
translated-from: 0961c93ce55b
---
# Repositories

Ein [Repository](glossary.md#repository) ist der Ort, an dem backdafuckup Backups speichert: dedupliziert, komprimiert,
und jeder [Restore-Point](glossary.md#restore-point) ist für sich vollständig. Backup-Jobs schreiben in ein Repository;
Copy-Jobs und Tape-Jobs kopieren daraus; jeder Restore liest daraus. Wie die Daten dort abgelegt sind, erklärt
[Wie Backups gespeichert werden](how-backups-are-stored.md).

Dieses Kapitel ist für Administratoren. Sie brauchen:
- die Rolle Administrator, um Repositories anzulegen, zu ändern und zu entfernen (Operatoren können Restore-Points
  importieren, die in der Konsole fehlen);
- ein Volume für die Backups: auf dem Backup-Server, auf einem [Backup-Proxy](glossary.md#backup-proxy) oder einen
  Bucket auf S3-kompatiblem Objektspeicher.

## Arten von Repositories {#kinds-of-repositories}

| Art | Wo die Daten liegen | Mehr dazu |
|---|---|---|
| Verzeichnis auf dem Backup-Server | Ein auf dem Backup-Server eingehängtes Volume, zum Beispiel eine iSCSI- oder FC-LUN | [Ein Verzeichnis-Repository hinzufügen](#add-a-directory-repository) |
| Verzeichnis auf einem Backup-Proxy | Ein Volume der Maschine des Proxys, zum Beispiel ein Repository-Datenträger | [Ein Repository auf einem Backup-Proxy hinzufügen](#add-a-repository-on-a-backup-proxy) |
| S3-Objektspeicher | Ein Ordner eines Buckets, in Ihrem Rechenzentrum oder bei einem Anbieter | [S3-Repositories](s3-repositories.md) |
| Scale-out | Mehrere Verzeichnisse auf verschiedenen Volumes, als ein Repository genutzt | [Scale-out-Repositories](scale-out.md) |

Ein Repository beschreibt sich selbst. Wenn Sie ein Verzeichnis oder den Ordner eines Buckets hinzufügen, der schon
ein backdafuckup-Repository enthält, wird es samt seinen Restore-Points importiert. So holen Sie Repositories zurück,
nachdem der Backup-Server oder seine Datenbank verloren ging (siehe
[Den Server nach einem Verlust wiederherstellen](server.md#restore-the-server-after-a-loss)).

## Was die Seite zeigt {#what-the-page-shows}

Öffnen Sie **Backup Infrastructure → Repositories**.

![Backup Repositories: ein Verzeichnis auf dem Backup-Server und ein S3-Bucket, mit Platz, Restore-Points und Speicherart](images/repositories.png)

- Die Kacheln oben zählen die Repositories, den belegten Platz derer mit einem Limit, die Restore-Points und was
  **Needs attention**.
- Die Filterknöpfe zeigen eine Art: **All**, **On the server**, **On proxies**, **S3**, **Scale-out** oder nur, was
  **Needs attention**: Repositories, die offline, zu 80 % oder mehr voll oder in Wartung sind oder noch eine Datei pro
  Chunk speichern.
- Jede Art hat ihre eigene Tabelle. **State** sagt, ob das Repository online ist. **Space** zeigt den freien Platz
  seines Volumes (oder sein Kontingent bei S3). **Restore points** zählt sie mit der Größe der Datenträger, die sie
  enthalten. **Storage** sagt, wie das Repository seine Daten ablegt: **Pack files** oder **One file per chunk** bei
  einem älteren Repository (siehe
  [Ein älteres Repository auf Pack-Dateien umstellen](#convert-an-older-repository-to-pack-files)).
- Der Name öffnet die eigene Seite des Repositorys (siehe [Ein Repository öffnen](#open-a-repository)).
- Die Zahl der Restore-Points öffnet **Backups** mit nur den Backups dieses Repositorys; bei einem Scale-out-Repository
  mit denen aller seiner Extents. **Backups in this repository** im Menü der Zeile macht dasselbe.
- Das Menü (**⋮**) am Ende jeder Zeile enthält die unten beschriebenen Aktionen.

## Ein Repository öffnen {#open-a-repository}

Wählen Sie den Namen eines Repositorys oder **Open** in seinem Menü (**⋮**). Jeder mit einer globalen Rolle sieht die
Seite. Ein Scale-out-Repository hat eine eigene Seite mit demselben Inhalt (siehe
[Die Scale-out-Seite](scale-out.md#the-scale-out-page)); ein Extent öffnet sein Scale-out-Repository.

- Die Kacheln zeigen:
  - den freien Platz;
  - die Restore-Points, mit den Objekten, zu denen sie gehören, und den SQL-Server-Backups;
  - was die Backups gespeichert haben (≈, nach Deduplizierung und Kompression);
  - die Datenreduktion: die Größe der gesicherten Datenträger geteilt durch das, was sie gespeichert haben.
- Darunter folgen der Pfad oder Bucket, wer das Repository hält, sein Speicherformat und seine Blockgröße, seine
  Verschlüsselung und seine letzte Wartungs-Session.
- **Contents** listet die Backups des Repositorys nach **Backup-Job**, dann nach **Kopier-Job**, dann **Without job**
  (Restore-Points gelöschter Jobs oder von Band zurückgeholte). Jeder Job listet seine VMs, Computer und Namespaces mit:
  - ihren Restore-Points (und SQL-Server-Backups);
  - dem, was sie gespeichert haben, und ihrem Anteil am Repository;
  - ihrem ältesten und neuesten Restore-Point.

  Wählen Sie den Namen eines Jobs, um ihn einzuklappen.
- **Show in Backups** im Menü (**⋮**) einer Zeile öffnet **Backups** mit nur diesem Job oder Objekt dieses
  Repositorys. Dort stellen Sie einzelne Restore-Points wieder her, prüfen oder löschen sie.
- Oben öffnet **Backups** alle Backups des Repositorys, **Import missing restore points** importiert, was dem Katalog
  fehlt (siehe [Im Katalog fehlende Restore-Points importieren](#import-restore-points-missing-in-the-catalog)), und
  **Remove unreferenced data now** startet einen Aufräumlauf (siehe
  [Nicht referenzierte Daten jetzt entfernen](#remove-unreferenced-data-now)).

## Ein Volume auf dem Backup-Server vorbereiten {#prepare-a-volume-on-the-backup-server}

Geben Sie dem Repository ein eigenes Volume: ein lokales Disk-Array oder eine LUN Ihres Speichers über iSCSI oder Fibre
Channel. Backups füllen ein Volume mit der Zeit; planen Sie für die gewünschte Aufbewahrung und behalten Sie den freien
Platz im Blick (siehe [Monitoring mit Prometheus](monitoring.md)).

Unter Linux läuft der Dienst als Benutzer `backdafuckup` und darf nur in die Verzeichnisse schreiben, die seine
systemd-Unit erlaubt. Die Unit, die mit backdafuckup kommt, erlaubt `/mnt/backup`. Für einen anderen Einhängepunkt:

1. Hängen Sie das Volume an einem festen Einhängepunkt ein, zum Beispiel mit einem Eintrag in `/etc/fstab`.
2. Lassen Sie den Dienstbenutzer dort schreiben:

   ```bash
   sudo chown backdafuckup:backdafuckup /srv/backup2
   ```

3. Erlauben Sie dem Dienst, dort zu schreiben. Führen Sie `sudo systemctl edit backdafuckup` aus und fügen Sie hinzu:

   ```ini
   [Service]
   ReadWritePaths=/srv/backup2
   ```

4. Starten Sie den Dienst neu, während keine Session läuft (**Home** zeigt, was **Running now** ist):

   ```bash
   sudo systemctl restart backdafuckup
   ```

Unter Windows läuft der Dienst als Local System und kann auf jedes lokale Volume schreiben. Geben Sie dem Volume einen
Laufwerksbuchstaben, der bleibt, zum Beispiel `E:`.

## Ein Verzeichnis-Repository hinzufügen {#add-a-directory-repository}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Infrastructure → Repositories** und wählen Sie **Add repository**.
2. Wählen Sie **Directory**.
3. **Name:** ein Name für das Repository. Jobs und Logs zeigen ihn.
4. **On:** Behalten Sie **this backup server**.
5. **Path:** der vollständige Pfad des Verzeichnisses, zum Beispiel `/mnt/backup/repo1` oder `E:\backup\repo1`.
   backdafuckup legt das Verzeichnis an, wenn es nicht existiert. Ein Verzeichnis, das schon ein Repository enthält,
   wird mit seinen Restore-Points importiert.
6. **Block size:** Behalten Sie **1 MiB (recommended)**, wenn Sie keinen Grund haben (siehe unten).
7. **Compression level:** Behalten Sie 3. 0 schaltet die Kompression aus; höhere Stufen speichern weniger und brauchen
   mehr Prozessorzeit.
8. **Pack file size:** Behalten Sie **64 MiB (recommended)**. Wählen Sie 256 MiB für ein Repository, das Sie auf Tape
   kopieren oder auf Netzwerkspeicher halten, 16 MiB für ein kleines Repository.
9. **Max concurrent tasks:** wie viele Datenträger gleichzeitig in das Repository geschrieben werden dürfen, von allen
   Jobs zusammen (Voreinstellung 4). Ein Datenträger über dem Limit wartet auf einen freien Platz, und sein Session-Log
   sagt das. Senken Sie den Wert für ein langsames Volume; wie viele VMs und Datenträger ein Job gleichzeitig liest,
   stellen Sie im Job unter **Transport and performance** ein.
10. **Encryption:** **None** oder ein Schlüssel der [Schlüsselliste](keys.md) (siehe [Verschlüsselung](#encryption)).
11. Wählen Sie **Add**.

Das Repository erscheint unter **On the backup server**. Wählen Sie es als **Backup repository** eines Jobs
([Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job)).

### Blockgröße, Kompression und Pack-Größe {#block-size-compression-and-pack-size}

Diese drei Einstellungen werden beim Anlegen in das Repository geschrieben und lassen sich später nicht ändern. Wenn
Sie ein vorhandenes Repository importieren, gelten seine eigenen Einstellungen, und die Werte im Formular werden
ignoriert.

- **Block size** ist die Größe der Stücke, in die die Datenträger zerlegt werden. Kleinere Stücke finden mehr doppelte
  Daten, ergeben aber mehr Stücke, über die Buch geführt werden muss; größere Stücke passen zu großen Datenträgern, die
  sich wenig ändern. Verwenden Sie für alle Ihre Repositories dieselbe Blockgröße: Ein Copy-Job, die Extents eines
  Scale-out-Repositorys und eine von Tape zurückgeholte Kopie brauchen alle dieselbe Blockgröße in Quelle und Ziel.
- **Compression level** ist eine Zahl von 0 bis 19.
- **Pack file size** ist die Größe der Dateien, in denen die Stücke zusammen gespeichert werden. Weniger, größere
  Dateien lassen sich schneller auf Tape und auf Netzwerkspeicher kopieren.

## Ein Repository auf einem Backup-Proxy hinzufügen {#add-a-repository-on-a-backup-proxy}

Ein Repository kann statt auf dem Backup-Server auf einem Backup-Proxy liegen. Dann hält der Agent des Proxys das
Repository, und der Server erreicht es über den Proxy. Wenn dieser Proxy die Datenträger einer VM selbst lesen kann,
läuft das Backup auf dem Proxy, und seine Daten laufen nicht über den Backup-Server.

Sie brauchen:
- die Rolle Administrator;
- einen Proxy, der online ist und unter **Backup Infrastructure → Backup Proxies** in seiner Spalte **Can**
  **Repositories** zeigt (siehe [Backup-Proxys](proxies.md));
- ein Volume auf der Maschine des Proxys. Unter Linux ist der einfachste Weg ein
  [Repository-Datenträger](proxies.md#repository-disks), den der Proxy selbst vorbereitet. Ein anderes Verzeichnis auf
  einem Linux-Proxy braucht dieselbe Berechtigung wie auf dem Backup-Server: Führen Sie auf dem Proxy
  `sudo systemctl edit backdafuckup-proxy` aus, fügen Sie unter `[Service]` `ReadWritePaths=` mit dem Verzeichnis hinzu
  und starten Sie dann den Proxy-Dienst neu. Unter Windows funktioniert jedes lokale Volume, zum Beispiel `R:\repo1`.

Die Schritte:

1. Wählen Sie **Add repository** und dann **Directory**.
2. **Name:** ein Name für das Repository.
3. **On:** Wählen Sie den Proxy. Nur Proxys, die Repositories halten können, stehen in der Liste.
4. **Path on the proxy:** der vollständige Pfad auf der Maschine des Proxys. Hat der Proxy Repository-Datenträger,
   erscheinen sie als Chips unter dem Feld: Wählen Sie einen, um seinen Pfad zu übernehmen.
5. Stellen Sie **Block size**, **Compression level**, **Pack file size** und **Encryption** ein wie für ein Verzeichnis
   auf dem Server.
6. Wählen Sie **Add**.

Das Repository erscheint unter **On backup proxies**, mit dem Namen des Proxys. Was Sie wissen sollten:

- Solange der Proxy offline ist, sind auch seine Repositories offline: Backups in sie schlagen mit dem Grund fehl, und
  aus ihnen lässt sich nichts wiederherstellen. Sie kommen zurück, wenn sich der Proxy wieder verbindet.
- Restores, Prüfung und das Aufräumen ungenutzter Daten funktionieren wie bei einem Repository auf dem Server. Restores
  lesen über das Netzwerk zwischen Server und Proxy.
- Ein Proxy, der Repositories hält, lässt sich nicht entfernen. Ein neues Installations-Token für ihn nimmt seine
  Repositories offline, bis der Agent wieder installiert ist.
- Netzwerk-Ports für Backups, die von Proxy zu Proxy gehen oder die der Proxy über NBD liest:
  [Repositories auf einem Proxy](proxies.md#repositories-on-a-proxy).

## Verschlüsselung {#encryption}

Ein Repository jeder Art lässt sich mit einem Schlüssel der [Schlüsselliste](keys.md) verschlüsseln. Sie wählen den
Schlüssel unter **Encryption**, wenn Sie das Repository hinzufügen; später lässt er sich nicht ändern. Die Dateien eines
verschlüsselten Repositorys zeigen nur ihre Größen und wie viele es sind:

- die Daten, die Manifeste, die Datenträger-Indizes und die Metadaten sind verschlüsselt (AES-256-GCM);
- die Namen von Ordnern und Dateien nennen weder Maschinen noch Zeiten;
- die Datenstücke liegen unter verschlüsselten Namen, sodass niemand prüfen kann, ob eine bekannte Datei im Repository
  liegt.

Die Liste zeigt **encrypted** und den Fingerabdruck des Schlüssels unter **Storage**, bei S3 unter **Protection**.

Was Sie wissen sollten:

- Restores, Verify, Copy-Jobs, Tape-Jobs und das Aufräumen funktionieren wie bisher. Eine Kopie in ein Repository ohne
  Verschlüsselung und ein Tape-Job in einen Pool ohne Verschlüsselung legen die Daten dort unverschlüsselt ab; ihre
  Formulare und Session-Logs warnen.
- Ein vorhandenes Repository lässt sich nachträglich nicht verschlüsseln. Um seine Restore-Points zu verschlüsseln,
  fügen Sie ein verschlüsseltes Repository hinzu und kopieren Sie sie mit einem [Backup-Copy-Job](copy-jobs.md) hinein.
- Ein Backup-Proxy braucht einen Agent, der verschlüsselte Repositories halten kann; ein älterer Agent wird mit dem
  Grund abgelehnt.
- Ein Restore von Tape entpackt den Restore-Point in einen Cache auf der Platte des Servers, der nicht verschlüsselt ist.
- Ein anderer Server fügt ein verschlüsseltes Repository nur mit seinem Schlüssel hinzu (siehe
  [Einen vorhandenen Schlüssel hinzufügen](keys.md#add-an-existing-key)). Ohne ihn wird das Repository mit dem
  Fingerabdruck des Schlüssels abgelehnt, den es braucht.

## Eine zweite Kopie behalten {#keep-a-second-copy}

Ein Repository ist eine Kopie Ihrer Backups. Geht sein Volume verloren, gehen seine Restore-Points verloren. Behalten
Sie eine zweite Kopie an einem anderen Ort:
- Kopieren Sie Restore-Points mit einem [Backup-Copy-Job](copy-jobs.md) in ein anderes Repository (ein anderes Volume,
  ein anderes Gebäude, S3);
- schreiben Sie sie auf [Tape](tape.md).

## Backups aus einem Repository löschen {#delete-backups-from-a-repository}

Löschen Sie alle Restore-Points eines Jobs, einer VM, eines Computers oder eines Namespaces eines Jobs oder alle
Backups ohne Job auf einmal aus einem Repository. Sie brauchen die Rolle Administrator. Gelöschte Backups lassen sich
weder wiederherstellen noch zurückholen.

1. Öffnen Sie das Repository (siehe [Ein Repository öffnen](#open-a-repository)).
2. Öffnen Sie unter **Contents** das Menü (**⋮**) des Jobs oder des Objekts darin und wählen Sie
   **Delete from disk…**.
3. Die Vorschau zeigt, wie viele Restore-Points und SQL-Server-Backups gehen und etwa wie viel sie gespeichert haben.
   Unter **Kept** nennt sie die, die bleiben, und warum: Eine Instant Recovery läuft aus ihnen, oder sie sind
   unveränderlich ([Object Lock](s3-repositories.md#object-lock)).
4. Wählen Sie **Delete…**; die Schaltfläche nennt, was geht.

Die Backups verschwinden sofort aus den Listen. Eine **Maintenance**-Session des Repositorys (eine pro Extent eines
Scale-out-Repositorys) löscht sie und entfernt danach die Daten, die kein anderes Backup nutzt. Sie startet, wenn kein
Backup läuft. Ihr Log nennt jeden gelöschten Restore-Point, die SQL-Server-Backups je VM und die, die bleiben, weil
eine Session sie inzwischen benutzt. Haben sich die Backups seit der Vorschau geändert, wird nichts gelöscht, und die
Vorschau zeigt die neuen Zahlen.

Wenn Sie die Session stoppen, stehen die Backups, die sie noch nicht gelöscht hat, wieder in den Listen; ihre
Zusammenfassung sagt, wie viele. Hält der Backup-Server inzwischen an, bleiben sie markiert und werden gelöscht, sobald
er wieder startet.

SQL-Server-Backups gehen nur mit, wenn kein Job sie mehr behält: die unter **Without job** und die eines entfernten
Kopier-Jobs. Die SQL-Server-Backups eines bestehenden Jobs bleiben und folgen seiner Aufbewahrung (siehe
[SQL-Server-Datenbanken](sql-server.md)); die Vorschau sagt das.

## Im Katalog fehlende Restore-Points importieren {#import-restore-points-missing-in-the-catalog}

Die Konsole führt einen Katalog aller Restore-Points. Wenn ein Repository Restore-Points enthält, die der Katalog nicht
kennt, importieren Sie sie. Das kommt vor, wenn die Datenbank des Backup-Servers aus einem älteren Backup
wiederhergestellt wurde oder wenn Sie die Dateien eines Repositorys selbst zurückgeholt haben.

Sie brauchen die Rolle Operator.

1. Öffnen Sie **Backup Infrastructure → Repositories**.
2. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Import restore points missing in the catalog**.

backdafuckup liest das Repository (jeden Extent eines Scale-out-Repositorys außer denen in Wartung) und fügt jeden
fehlenden Restore-Point und jedes fehlende SQL-Server-Backup hinzu. Kopien von Restore-Points, die der Katalog schon in
einem anderen Repository kennt, werden ausgelassen. Eine Meldung sagt, wie viele importiert wurden oder dass nichts
fehlte, und wie viele Kopien ausgelassen wurden.

## Nicht referenzierte Daten jetzt entfernen {#remove-unreferenced-data-now}

Wenn Restore-Points gelöscht werden, bleiben ihre Daten im Repository, bis ein Aufräumlauf entfernt, was kein
Restore-Point mehr nutzt. backdafuckup startet diesen Aufräumlauf von selbst, nachdem die Aufbewahrung eines Jobs
Restore-Points gelöscht hat und nachdem Sie einen Restore-Point löschen. Starten Sie ihn von Hand, wenn Sie den Platz
sofort brauchen, zum Beispiel nachdem Sie viele Restore-Points gelöscht haben.

Sie brauchen die Rolle Administrator.

1. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Remove unreferenced data now**.
2. Die Konsole öffnet die Session. Sie erscheint unter **History** als **Maintenance**-Session.

Backups und Restores laufen weiter, während sie läuft. Bei einem Scale-out-Repository läuft eine Session pro Extent.
Pack-Dateien, die noch teilweise genutzt werden, werden erst neu geschrieben, wenn genug von ihnen ungenutzt ist; den
Rest ihres Platzes gibt ein späterer Lauf frei.

## Ein älteres Repository auf Pack-Dateien umstellen {#convert-an-older-repository-to-pack-files}

Repositories, die ältere Versionen von backdafuckup angelegt haben, speichern jedes Datenstück in einer eigenen Datei.
**Storage** zeigt dann **One file per chunk**, und das Repository steht unter **Needs attention**. Millionen kleiner
Dateien machen Aufräumläufe, Prüfung, Kopien und Tape-Jobs langsam. Stellen Sie ein solches Repository auf
Pack-Dateien um.

Sie brauchen die Rolle Administrator.

1. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Convert to pack files…**.
2. Lesen Sie die Meldung und wählen Sie **Convert**.

Neue Backups schreiben sofort Pack-Dateien und verwenden die vorhandenen Daten weiter. Die vorhandenen Daten werden in
Wartungsläufen von jeweils bis zu vier Stunden gepackt, die neuesten Restore-Points zuerst, während die Backups
weiterlaufen. Bis das fertig ist, zeigt **Storage** „packing old chunks“, und das Menü bietet
**Continue packing old chunks**, um den nächsten Lauf sofort zu starten.

> [!WARNING]
> Es gibt keinen Weg zurück. Nach der Umstellung können nur Versionen von backdafuckup, die Pack-Dateien kennen, das
> Repository öffnen.

## Ein Repository aus der Konsole entfernen {#remove-a-repository-from-the-console}

Das Entfernen eines Repositorys nimmt es samt seinen Restore-Points aus der Konsole. Die Daten auf seinem Volume oder in
seinem Bucket bleiben erhalten. Fügen Sie später denselben Pfad wieder hinzu, um das Repository mit seinen
Restore-Points zu importieren.

Sie brauchen die Rolle Administrator.

1. Ändern oder löschen Sie die Backup-Jobs und Copy-Jobs, die in das Repository schreiben.
2. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Remove from the console (data is kept)**.
3. Wählen Sie **Remove**.

Die Konsole lehnt ab, solange SQL-Server-Datenbanken aus dem Repository bereitgestellt, wiederhergestellt oder
exportiert werden und solange Dateibrowser auf seinen Restore-Points offen sind. Beenden Sie zuerst die Bereitstellung
oder schließen Sie sie. Ein Repository auf einem Proxy wird auf dem Proxy geschlossen; sein Verzeichnis bleibt dort.
Wie Sie einen Extent eines Scale-out-Repositorys entfernen, steht in
[Einen Extent entfernen](scale-out.md#remove-an-extent); ein Scale-out-Repository geht mit seinen Extents (siehe
[Ein Scale-out-Repository entfernen](scale-out.md#remove-a-scale-out-repository)).
