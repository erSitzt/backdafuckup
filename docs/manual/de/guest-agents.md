---
audience: [administrator, operator]
group: back-up
order: 18
translated-from: 348d61afbccb
---
# Gast-Agenten und anwendungskonsistente Backups

Ein VM-Snapshot allein ist [absturzkonsistent](glossary.md#crash-consistent): wie ein Stromausfall. Der
backdafuckup-Agent in einer Windows-VM macht Backups [anwendungskonsistent](glossary.md#application-consistent). Er
bittet Windows ([VSS](glossary.md#vss)), SQL Server, Active Directory, Exchange und die anderen VSS-fähigen Anwendungen
einzufrieren, während der VM-Snapshot gemacht wird. Derselbe Agent führt auch SQL-Server-Log-Backups aus, schreibt
wiederhergestellte Dateien in die VM zurück und sichert [physische Computer](computers.md).

Zum Einrichten und Installieren von Agenten brauchen Sie die Rolle Administrator. Ein Operator kann einen Agenten testen.

## Was der Agent braucht {#what-the-agent-needs}

- Windows Server 2016 oder neuer oder Windows 10 oder 11 für den Standard-Build (er braucht keine Runtime). Ältere
  Systeme wie Windows Server 2012 R2 bekommen einen Build für .NET Framework 4.8, das installiert sein muss.
- Die VM erreicht den Backup-Server über HTTPS, Port 9555. Der Agent verbindet sich nur ausgehend; in der VM muss nichts
  geöffnet werden. Siehe [Voraussetzungen und Netzwerk-Ports](requirements.md).
- Für die Installation aus der Konsole: Die Gast-Tools (XCP-ng oder Citrix VM Tools, VMware Tools, die
  Hyper-V-Integrationsdienste) melden die Adressen der VM, und die VM nimmt SMB (Port 445) vom Backup-Server an.

Der Agent findet seine VM selbst; zuzuordnen ist nichts.

## Die Server-Adresse festlegen {#set-the-server-address}

Die Agenten brauchen eine Adresse, unter der sie den Backup-Server erreichen.

1. Öffnen Sie **Backup Infrastructure → Guest Agents** und klappen Sie **Settings** auf.
2. Geben Sie unter **Address under which the guests reach this server** die Adresse ein, zum Beispiel
   `https://backup01.example.com:9555/`. Die VMs müssen sie auflösen und erreichen können.
3. Wählen Sie **Save**.

Die Agenten pinnen das eigene Zertifikat des Servers (den Hash seines öffentlichen Schlüssels), daher funktioniert das
selbstsignierte Zertifikat des Servers, auch nachdem der Server es mit demselben Schlüssel erneuert hat. Verwendet der
Server ein Zertifikat einer Zertifizierungsstelle, zeigt die Seite keinen Pin; Windows prüft dann das Zertifikat,
verwenden Sie also eines, dem die VMs vertrauen.

**Agent builds** listet die Agent-Versionen, die dieser Server anbietet. Ohne Build lässt sich der Agent nicht
installieren.

## Den Agenten aus der Konsole installieren {#install-the-agent-from-the-console}

1. Fügen Sie unter **Administration → Credentials** ein Windows-Administratorkonto hinzu (siehe
   [Windows-Zugangsdaten](credentials.md#windows-credentials)).
2. Öffnen Sie **Backup Infrastructure → Guest Agents**.
3. Wählen Sie den **Pool**. Die Liste enthält auch die vCenter sowie die Hyper-V-Hosts und -Cluster.
4. Schalten Sie **VMs without agent** ein, um die VMs zu listen, die noch keinen Agenten haben, oder geben Sie einen
   Namen unter **Filter VMs** ein.
5. Wählen Sie die VMs.
6. Wählen Sie die **Windows credentials**.
7. Wählen Sie **Install agent**. Die Session der Installation öffnet sich und zeigt jede VM.

Der Server verbindet sich über SMB mit der ersten Adresse der VM, die er erreicht. Er kopiert den Agenten nach
`C:\Program Files\backdafuckup Agent`, legt den Dienst `BackdafuckupAgent` an und startet ihn. Läuft der Standard-Build
nicht dauerhaft, installiert er stattdessen den Build für .NET Framework 4.8. Ein vorhandener Agent wird ersetzt;
schlägt das Kopieren fehl, wird der alte Agent wieder gestartet, der Rechner behält also einen Agenten.

Ein Backup-Job kann dasselbe während seines Laufs tun: **Install the agent where it is missing, with** in seinem
Abschnitt [Gastverarbeitung](backup-jobs.md#guest-processing). In vSphere-VMs ohne erreichbaren SMB-Port installiert ein
Job den Agenten über die VMware Tools (siehe [VMware vSphere](vsphere.md)).

### Konten für die Push-Installation {#accounts-for-the-push-installation}

- Domänenkonten in der lokalen Gruppe Administratoren funktionieren direkt: `DOMAIN\user` oder `user@domain`.
- Lokale Konten: Die Benutzerkontensteuerung filtert Netzwerkanmeldungen lokaler Administratoren. Nur das integrierte
  `.\Administrator` funktioniert ohne Änderungen. Andere lokale Konten brauchen den Registry-Wert
  `LocalAccountTokenFilterPolicy` auf 1, was die Benutzerkontensteuerung schwächt.
- SMB-Signierung funktioniert. Blockiert eine Richtlinie NTLM, verwenden Sie das Setup-Paket.

## Mit dem Setup-Paket installieren {#install-with-the-setup-package}

Das Setup-Paket installiert den Agenten ohne die Push-Installation: als Startskript per Gruppenrichtlinie oder über Ihre
Softwareverteilung.

1. Wählen Sie auf **Backup Infrastructure → Guest Agents** **Download setup**. Sie bekommen eine ZIP-Datei mit beiden
   Builds, `agent.json` und `Install-Agent.cmd`.
2. Legen Sie die entpackten Dateien dort ab, wo die Computer sie lesen können.
3. Führen Sie `Install-Agent.cmd` als Administrator oder als Local System aus, zum Beispiel als Computer-Startskript.

Auf einem Computer, der den Agenten schon hat, kehrt das Skript sofort zurück: Der Agent aktualisiert sich selbst. Um
ihn neu zu installieren, führen Sie `Install-Agent.cmd --force` aus. So ziehen Sie den Agenten auch auf einen anderen
Backup-Server um: Führen Sie das Setup dieses Servers mit `--force` aus, dann meldet sich der Agent dort mit dessen
Enrollment-Secret an.

> [!WARNING]
> Die ZIP-Datei enthält das Registrierungsgeheimnis, mit dem sich ein neuer Agent beim Server registriert. Geben Sie nur
> den Computern Lesezugriff, die es brauchen. **Renew secret** unter **Settings** erzeugt ein neues Geheimnis:
> Vorhandene Setup-Pakete funktionieren für neue Installationen nicht mehr, und installierte Agenten arbeiten weiter.

## Einen Agenten prüfen {#check-an-agent}

**Backup Infrastructure → Guest Agents** listet die VMs des gewählten Pools mit ihren Agenten: Zustand, Hostname und
Windows-Version, Build, VSS-Provider, Adressen und letzter Kontakt. Der Zustand ist **online**, **offline**,
**updating** (der Agent aktualisiert sich nach einem Server-Update selbst) oder **not installed**.

Um zu prüfen, ob VSS in einer VM funktioniert, wählen Sie den Test-Knopf in der Zeile des Agenten (sein Tooltip beginnt
mit "Test VSS"). Der Agent bereitet vor, friert kurz ein und taut wieder auf, ohne Snapshot. Das Ergebnis und seine
Log-Zeilen erscheinen über der Liste. Sie brauchen die Rolle Operator.

Der Neustart-Knopf in der Zeile eines Agenten, der online ist (sein Tooltip ist "Restart agent"), beendet den Agenten;
sein Windows-Dienst startet ihn wieder, und er verbindet sich innerhalb von Sekunden neu. Bestätigen Sie mit
**Restart**. Der Agent lehnt ab, während er sichert, Dateien wiederherstellt, einen Restore-Point bereitstellt oder einen
SQL-Server- oder Active-Directory-Job ausführt; die Meldung sagt, was davon. Sie brauchen die Rolle Administrator.

Der Trenn-Knopf in der Zeile (sein Tooltip beginnt mit "Forget this agent") entfernt einen Agenten vom Server;
bestätigen Sie mit **Forget**. Der Schlüssel des Agenten funktioniert dann nicht mehr. Der Agent bleibt in der VM
installiert und registriert sich mit dem Registrierungsgeheimnis neu. Sie brauchen die Rolle Administrator.

## Wie die Gastverarbeitung funktioniert {#how-guest-processing-works}

Schalten Sie im Backup-Job im Abschnitt **Guest processing** die Einstellung
**Application-consistent backups through the backdafuckup agent** ein (siehe
[Gastverarbeitung](backup-jobs.md#guest-processing)). Mit der Methode **VSS for every VM** läuft ein Backup einer VM mit
dem Agenten so ab:

1. Vor dem Snapshot sammelt der Agent, was VSS weiß: Volumes, Writer und SQL-Server-Datenbanken mit ihren Dateien. Das
   kommt in den Restore-Point; Restores von SQL Server und Active Directory verwenden es.
2. Unmittelbar vor dem VM-Snapshot startet der Agent ein VSS-Backup. Die Anwendungen schreiben ihre Daten auf den
   Datenträger und pausieren; der Agent hält die Schreibzugriffe an.
3. Der Server macht den VM-Snapshot und taut den Gast sofort wieder auf. Das Session-Log zeigt, wie lange das
   Einfrieren, der Snapshot und das Anhalten gedauert haben, und den Zustand jedes VSS-Writers.

> [!IMPORTANT]
> Windows hält die Schreibzugriffe höchstens 10 Sekunden an. Der VM-Snapshot muss in dieser Zeit fertig sein. Sonst ist
> das Backup absturzkonsistent und die Session endet mit einer Warnung, oder die VM schlägt fehl, wenn der Job das so
> festlegt (**If the guest cannot be frozen**). Unter XCP-ng werden die Datenträger einer VM nacheinander in den
> Snapshot genommen, die Zeit wächst also mit der Zahl der Datenträger. Das Session-Log zeigt die Zeit jedes Snapshots.

Was den Snapshot kurz hält:
- weniger Datenträger im Snapshot: Lassen Sie Datenträger ohne Wert für das Backup in den Job-Einstellungen der VM aus,
  oder markieren Sie sie mit `[NOBAK]` (siehe
  [Datenträger von Backups auslassen](xcp-ng-pools.md#leave-disks-out-of-backups));
- ein Snapshot pro Speicher gleichzeitig, die Voreinstellung (siehe
  [Ein Snapshot pro Speicher gleichzeitig](xcp-ng-pools.md#one-snapshot-per-storage-at-a-time)).

Für VMs mit SQL Server 2022 oder neuer ist der SQL-Server-Snapshot nicht an die 10 Sekunden gebunden; siehe den
nächsten Abschnitt.

Das VSS-Backup ist ein Copy-only-Backup. SQL-Server-Backup-Ketten anderer Produkte (differenzielle Basis, Log-Backups)
bleiben unberührt, und Logs werden nicht abgeschnitten. Domain Controller sind die Ausnahme: Sie bekommen ein volles
VSS-Backup, damit Active Directory es festhält (siehe [Active Directory](active-directory.md)).

### Volumes, die nicht im Backup sind {#volumes-that-are-not-in-the-backup}

Zwei Arten von Volumes sind nicht im Restore-Point einer VM:
- **iSCSI-Datenträger in der VM:** Ein Datenträger, den Windows in der VM selbst mit seinem iSCSI-Initiator verbindet,
  ist kein Datenträger der VM, der VM-Snapshot enthält ihn also nicht.
- **Vom Backup ausgelassene Datenträger:** Datenträger, die der Job auslässt (siehe
  [Einstellungen je VM](backup-jobs.md#settings-per-vm)), mit `[NOBAK]` markierte Datenträger und vSphere-Datenträger,
  von denen sich kein Snapshot machen lässt (unabhängige Datenträger, Raw Device Mappings). Der Server nennt sie dem
  Agenten, der ihre Volumes über die IDs der Datenträger findet: unter XCP-ng die UUID des VDI, unter vSphere die UUID
  des Datenträgers. vSphere gibt einem Gast diese IDs nur mit `disk.EnableUUID = TRUE` in den erweiterten Einstellungen
  der VM, was beim nächsten Aus- und Einschalten der VM wirksam wird. Ohne sie warnt die Session, dass der Agent nicht
  erkennen kann, welche Volumes auf den ausgelassenen Datenträgern liegen.

Der Agent lässt solche Volumes aus VSS heraus, damit sie das Einfrieren nicht aufhalten können. Das Session-Log nennt
sie nach **left out of VSS and not in the backup**.

SQL-Server-Datenbanken mit Dateien auf einem solchen Volume sind nicht im Restore-Point:
- die Session endet für jede von ihnen mit einer Warnung;
- sie kommen nicht in den SQL-Server-Katalog;
- der SQL-Server-Snapshot lässt sie in Ruhe, die Backup-Historie von SQL Server verzeichnet also kein Backup von ihnen.

Sichern Sie sie auf andere Weise, oder verschieben Sie ihre Dateien auf einen Datenträger, den das Backup enthält.

## Der SQL-Server-Snapshot {#the-sql-server-snapshot}

Wenn der VM-Snapshot länger dauert, als VSS erlaubt, wählen Sie im Job die Methode
**SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs** und ein **SQL Server account**. Für VMs mit
SQL Server 2022 oder neuer verwendet der Agent dann das eigene Snapshot-Backup von SQL Server statt des Einfrierens
durch VSS:

1. VSS sammelt nur, was es weiß (Datenbanken, Dateien, Volumes), und endet sofort.
2. Der Agent hält die Schreibzugriffe jeder Benutzerdatenbank an, jede auf ihrer eigenen Verbindung. Lesen geht weiter;
   Schreibzugriffe warten. Das Session-Log sagt, wie viele Datenbanken angehalten wurden.
3. Der Server macht den VM-Snapshot. Er ist nicht an die 10 Sekunden von VSS gebunden.
4. Der Agent verzeichnet den Snapshot in SQL Server als Vollbackup jeder Datenbank, was die Schreibzugriffe fortsetzt.
   Die Beschreibung des Backups kommt in den Restore-Point.

Schlägt der Snapshot fehl, setzt der Agent die Schreibzugriffe fort, ohne etwas zu verzeichnen. Er setzt sie auch fort,
wenn der Server den Snapshot nicht innerhalb von 2 Minuten meldet; die Grenze wird in der
[Konfigurationsreferenz](configuration.md) eingestellt. Hält der Agent an oder verliert er seine Verbindung zu SQL
Server, setzt SQL Server die Schreibzugriffe von selbst fort.

### SQL-Server-Backup-Typ {#sql-server-backup-type}

Der **SQL Server backup type** des Jobs entscheidet, wie der Snapshot in der Backup-Historie von SQL Server erscheint:
- **Full backup (in the backup chain)**, die Voreinstellung für neue Jobs: ein reguläres Vollbackup. Log-Backups und
  differenzielle Backups bauen darauf auf, auch die anderer Werkzeuge. Für eine Datenbank im Wiederherstellungsmodell
  FULL oder BULK_LOGGED, die nie ein reguläres Vollbackup hatte, beginnt es die Log-Kette. Ab dann geben nur
  Log-Backups das Transaktionslog frei, das Log wächst also, bis Log-Backups laufen. Die Session endet mit einer Warnung,
  die solche Datenbanken nennt.
- **Copy-only backup (outside the backup chain):** ändert nichts an den Backup-Ketten. Wählen Sie es für VMs, deren
  SQL-Server-Backups ein anderes Werkzeug mit differenziellen Backups macht. Log-Backups einer bestehenden Kette lassen
  sich weiterhin darauf wiederherstellen, aber es beginnt keine Kette.

Bei beiden Typen warnt die Session vor Datenbanken im Wiederherstellungsmodell FULL oder BULK_LOGGED mit einer
Log-Kette, aber seit mehr als einem Tag ohne Log-Backup, durch welches Werkzeug auch immer: Ihr Log wächst.
VSS-Backups sind immer Copy-only (Domain Controller: voll), auch für VMs dieser Methode, die auf VSS ausweichen.

### VMs, die stattdessen VSS verwenden {#vms-that-use-vss-instead}

Kann der Agent keine einzige Datenbank anhalten, verwendet dasselbe Backup das Einfrieren durch VSS. Das Session-Log sagt
warum:
- die VM hat keinen SQL Server oder nur einen älter als 2022 (ein Hinweis);
- der Agent hat sich noch nicht aktualisiert (ein Hinweis);
- der SQL Server ist 2022 oder neuer, aber keine Datenbank ließ sich anhalten, zum Beispiel mangels Rechten (eine
  Warnung).

Ein Job kann daher SQL Server und andere VMs enthalten. Wurde mindestens eine Datenbank angehalten, bleibt die VM beim
SQL-Server-Snapshot; Datenbanken anderer Instanzen darin (zum Beispiel ein älterer SQL Server neben SQL Server 2022)
sind dann absturzkonsistent, mit dem Grund.

### Was der SQL-Server-Snapshot bedeutet {#what-the-sql-server-snapshot-means}

- Die SQL-Server-Datenbanken sind anwendungskonsistent; Dateien außerhalb von SQL Server sind absturzkonsistent. Der
  Restore-Point zeigt **crash-consistent** in Grau und **SQL-consistent** in Grün, wenn jede Datenbank verzeichnet
  wurde.
- Die Session endet mit einer Warnung, wenn sich eine Datenbank nicht anhalten ließ (offline, fehlende Rechte).
- Die Systemdatenbanken (master, model, msdb) lassen sich nicht anhalten. Sichern Sie sie nativ, zum Beispiel mit den
  Backups **System databases (master, msdb, model)** des Jobs (siehe
  [SQL-Server-Backups (Log-Kette)](backup-jobs.md#sql-server-backups-log-chain)).
- Schreibzugriffe warten, solange der Snapshot dauert. Anwendungen mit einem kurzen Befehls-Timeout (oft 30 Sekunden)
  können währenddessen Fehler sehen; ein Schreibzugriff, dessen Client aufgegeben hat, wird danach trotzdem
  festgeschrieben. Halten Sie den Snapshot kurz, wie oben beschrieben.
- Das Konto ist ein Windows-Konto oder ein SQL-Server-Login, das auf den Instanzen `sysadmin` ist. Der Agent speichert
  es nie.
- SQL Server Express funktioniert ebenfalls.
- Das Dienstkonto von SQL Server schreibt eine kleine Metadatendatei in den Backup-Ordner der Instanz; der Agent löscht
  sie.

## Konsistenz von Restore-Points {#consistency-of-restore-points}

**Backups & Restore** zeigt die Konsistenz jedes Restore-Points als Chip:

| Chip | Bedeutung |
|---|---|
| **application-consistent** (grün) | Der Gast hat seine Schreibzugriffe für den Snapshot angehalten. Anwendungen starten wie nach einem sauberen Herunterfahren. |
| **crash-consistent** (grau) | Wie nach einem Stromausfall: was ein Backup ohne Gastverarbeitung verspricht, oder die Dateien außerhalb von SQL Server beim SQL-Server-Snapshot. |
| **crash-consistent** (orange, mit Warnung) | Weniger, als der Job versprochen hat: Der Gast ließ sich nicht einfrieren, oder die Datenträger wurden nacheinander erfasst. Der Tooltip sagt warum. |
| **SQL-consistent** (grün) | Jede SQL-Server-Benutzerdatenbank im Restore-Point ist anwendungskonsistent. |
| "SQL 2/3 consistent" (orange) | Einige Datenbanken sind nur absturzkonsistent; der SQL-Server-Browser des Restore-Points sagt warum. |
| **RAM** | Ein Snapshot mit Arbeitsspeicher. |
| **AD** | Ein Domain Controller. |

Die Systemdatenbanken zählen für **SQL-consistent** nicht. Um die Restore-Points zu finden, die weniger konsistent sind
als versprochen, stellen Sie den Filter **Consistency** auf **Crash-consistent with a warning**.

## Was der Agent im Gast tut {#what-the-agent-does-in-the-guest}

- Sein Ordner ist `%ProgramFiles%\backdafuckup Agent`, nur für SYSTEM und Administratoren lesbar. Er enthält das
  Programm, `agent.json` (Server-Adresse, Pin, Registrierungsgeheimnis), den eigenen Schlüssel des Agenten und
  `agent.log`.
- Der Dienst `BackdafuckupAgent` läuft als Local System und startet nach einem Fehler neu. Er registriert seinen eigenen
  VSS-Provider, der nur am Einfrieren durch backdafuckup teilnimmt; andere Backup-Produkte verwenden weiter den Provider
  von Windows.
- Der Agent hält eine HTTPS-Anfrage zum Server offen und wartet auf Aufgaben. Er führt keine Befehle oder Skripte aus,
  die der Server sendet: Der Server kann ihn nur um die Aufgaben bitten, für die er gebaut ist, etwa das Einfrieren für
  einen Snapshot, SQL-Server-Backups und -Restores und das Wiederherstellen von Dateien. Das einzige Programm, das er vom
  Server übernimmt, ist sein eigenes Update.
- Nach einem Server-Update lädt der Agent seine neue Version herunter, prüft sie und startet neu. Das geschieht nie
  während eines Backups.

> [!IMPORTANT]
> Ein Restore schreibt Dateien über ihren Agenten in eine VM, als Local System. Jeder mit der Rolle Restore operator,
> global oder auf einer Objektgruppe, die die VM enthält, kann das. Vergeben Sie diese Rollen entsprechend (siehe
> [Benutzer, Rollen und Anmeldung](users-and-roles.md)).

Um den Agenten zu entfernen, führen Sie dies in der VM als Administrator aus:

```
"%ProgramFiles%\backdafuckup Agent\backdafuckup-agent.exe" uninstall
```

Es entfernt den Dienst, den VSS-Provider und den Ordner (den Ordner einige Sekunden nach dem Ende des Befehls).

## Microsoft Defender for Endpoint {#microsoft-defender-for-endpoint}

Für Endpoint-Schutz sieht die Push-Installation wie ein Angriff aus: eine Datei, die auf eine Administratorfreigabe
kopiert wird, ein Dienst, der aus der Ferne angelegt und als Local System gestartet wird. Laufende Agenten sind nicht
betroffen; sie verbinden sich nur ausgehend mit dem Backup-Server.

Was Defender melden kann:

| Meldung | Ursache |
|---|---|
| "Suspicious service creation initiated remotely", "File dropped and launched from remote location", "Possible lateral movement" | Die Push-Installation selbst: Kopieren über SMB, Dienststeuerung aus der Ferne. |
| "Suspicious file registered as a service" | Der Dienst `BackdafuckupAgent` wird bei der ersten Installation angelegt. |
| Ein Malware-Urteil, das auf `!ml` endet | Keine bekannte Malware: ein Urteil des maschinellen Lernens für ein Programm, das wenige Computer gesehen haben. Jede neue Agent-Version hat einen neuen Hash. |

### Das Setup-Paket bevorzugen {#prefer-the-setup-package}

Das [Setup-Paket](#install-with-the-setup-package), ausgeführt als Startskript per Gruppenrichtlinie oder über Ihre
Softwareverteilung, vermeidet das Verhalten aus der Ferne vollständig. Einmal installiert, aktualisiert sich der Agent
selbst vom Server.

### Die Agent-Dateien zulassen {#allow-the-agent-files}

Ein Zulassen-Indikator für die Datei-Hashes des Agenten beendet ein Malware-Urteil. Die Hashes ändern sich mit jeder
Agent-Version.

1. Laden Sie das Setup-Paket herunter und entpacken Sie es.
2. Berechnen Sie in PowerShell im entpackten Ordner die Hashes der Programmdateien beider Builds:

   ```powershell
   Get-ChildItem .\net10, .\net48 -File -Include *.exe, *.dll -Recurse | Get-FileHash -Algorithm SHA256
   ```

3. Öffnen Sie im Defender-Portal *Settings → Endpoints → Indicators → File hashes*, wählen Sie *Add item* und fügen Sie
   jeden Hash mit der Aktion *Allow* hinzu.

Sind Ihre Agent-Builds mit Ihrem eigenen Zertifikat signiert, ersetzt ein Indikator vom Typ Certificate die Hashes und
übersteht Updates. Defender beachtet nur Zertifikate, denen die Computer vertrauen: Verteilen Sie das öffentliche
Zertifikat per Gruppenrichtlinie an die Vertrauenswürdigen Herausgeber (und bei einem selbstsignierten Zertifikat an die
Vertrauenswürdigen Stammzertifizierungsstellen), und erst nachdem Sie entschieden haben, diesen Builds zu vertrauen. Das
beendet auch SmartScreen-Warnungen.

### Die Verhaltens-Alerts optimieren {#tune-the-behavior-alerts}

Regeln zur Optimierung von Alerts lassen sich nur im Portal anlegen.

1. Öffnen Sie einen Alert, den die Installation ausgelöst hat, und wählen Sie *Tune alert*.
2. Halten Sie die Bedingungen eng und verknüpfen Sie sie mit AND: der Ordner `C:\Program Files\backdafuckup Agent\`, der
   Dienstname `BackdafuckupAgent` und, wo verfügbar, der Backup-Server als Remote-Gerät.
3. Verwenden Sie die Aktion *Resolve alert*, damit die Alerts sichtbar bleiben.

Optimieren Sie nicht das Anlegen von Diensten aus der Ferne im Allgemeinen.

### Prüfen, was passiert ist {#check-what-happened}

Im Advanced Hunting listet diese Abfrage die Dateien des Agenten nach Konto und Quelladresse:

```kusto
DeviceFileEvents
| where Timestamp > ago(7d)
| where FolderPath startswith @"C:\Program Files\backdafuckup Agent\"
| summarize Files = count(), Computers = dcount(DeviceId) by InitiatingProcessAccountName, RequestSourceIP
```
