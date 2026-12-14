---
audience: [administrator]
group: administration
order: 20
translated-from: 934d8a00761a
---
# Backup-Proxys

Ein [Backup-Proxy](glossary.md#backup-proxy) ist eine Maschine mit dem backdafuckup-Proxy-Agenten. Er liest und
schreibt Datenträger für den Backup-Server, nah an den Daten. Der Agent verbindet sich ausgehend mit dem Backup-Server;
dafür muss auf dem Proxy kein Port geöffnet werden.

Dieses Kapitel ist für Administratoren. Sie brauchen die Rolle Administrator, um Proxys anzulegen, zu ändern und zu
entfernen. Jeder mit einer globalen Rolle sieht sie unter **Backup Infrastructure → Backup Proxies**.

## Was ein Proxy tut {#what-a-proxy-does}

| Aufgabe | Proxy | Mehr dazu |
|---|---|---|
| vSphere-VMs sichern und wiederherstellen | Eine Linux-VM im vCenter. Der Server hängt jeden Datenträger des Snapshots einer VM an sie an ([HotAdd](glossary.md#hotadd)). vSphere-Backups brauchen mindestens einen, den Sie installieren oder den der Server als [verwaltete Proxy-VM](vsphere.md#managed-proxy-vms) selbst bereitstellt. | [VMware vSphere](vsphere.md) |
| Hyper-V-VMs sichern und wiederherstellen | Der Windows-Proxy-Agent auf jedem Hyper-V-Host oder Clusterknoten, als dessen [Host-Agent](glossary.md#host-agent). Der Server installiert ihn, wenn Sie den Host oder Cluster hinzufügen. | [Microsoft Hyper-V](hyper-v.md) |
| Array-Snapshots für Backups aus Storage-Snapshots lesen | Eine Linux- oder Windows-Maschine mit iSCSI-Zugriff auf das Storage-Array | [SAN-Zugriff für Storage-Snapshots](#san-access-for-storage-snapshots) |
| Repositories halten | Eine Linux- oder Windows-Maschine mit einem Volume für Backups | [Repositories auf einem Proxy](#repositories-on-a-proxy) |
| Angeschlossene Tape-Laufwerke bedienen | Eine Linux- oder Windows-Maschine, an der die Library angeschlossen ist | [Tape-Laufwerke an einem Proxy](#tape-drives-on-a-proxy) |

![Eine vSphere-Backup-Session: Der Backup-Proxy liest die Datenträger per HotAdd aus dem Datastore und sendet die Daten direkt ins Repository; nur Metadaten gehen an den Backup-Server](images/session-vsphere.png)

Ein Proxy kann mehreres davon. Die Spalte **Can** der Liste zeigt, was jeder Proxy kann: **HotAdd**, **SAN**,
**Repositories**, **Repository disks**, **Tape-capable**, **Hyper-V** und anderes. Ein Host-Agent zeigt hinter seinem
Hostnamen "Hyper-V host agent".

## Voraussetzungen {#requirements}

Jeder Proxy:
- erreicht den Backup-Server ausgehend auf TCP-Port 9555 (HTTPS);
- ist x64.

Ein Linux-Proxy:
- läuft unter jeder Distribution mit systemd; der Agent läuft als root als Dienst `backdafuckup-proxy`;
- für vSphere: ist eine VM im vCenter mit 2 vCPUs und 2 bis 4 GB Arbeitsspeicher, mit der erweiterten Einstellung
  `disk.EnableUUID = TRUE` und mit einem paravirtuellen SCSI-Controller, der freie Plätze für im laufenden Betrieb
  hinzugefügte Datenträger hat, idealerweise ein zweiter Controller (Bus 1) neben dem des Systemdatenträgers;
- für vSphere: sieht die Datastores der VMs, die er bedient. Stellen Sie einen Proxy auf jeden Host mit lokalen
  Datastores und einen pro Cluster für gemeinsame Datastores.

Ein Windows-Proxy:
- läuft unter Windows Server 2019 oder neuer, mit `curl.exe` (seitdem Teil von Windows);
- ist für Backups aus Storage-Snapshots gedacht: ein physischer Server, der die Arrays schon über iSCSI (mit MPIO)
  erreicht, zum Beispiel ein Backup-Proxy eines anderen Produkts. Er macht kein HotAdd und schreibt keine
  wiederhergestellten Datenträger.

Der Host-Agent auf einem Hyper-V-Host ist derselbe Windows-Agent, vom Server installiert; er schreibt auch
wiederhergestellte Datenträger. Siehe [Host-Agenten auf Hyper-V-Hosts](#host-agents-on-hyper-v-hosts).

## Einen Linux-Proxy hinzufügen {#add-a-linux-proxy}

1. Öffnen Sie **Backup Infrastructure → Backup Proxies** und wählen Sie **Add proxy**.
2. **Name:** wird in Job-Logs angezeigt, zum Beispiel der Name der Proxy-VM.
3. Wählen Sie **Create install token**.
4. Lassen Sie **Linux** gewählt.
5. Kopieren Sie den Befehl mit dem Kopier-Knopf und führen Sie ihn als root auf der Proxy-Maschine aus.
6. Wählen Sie **Done**.

Der Befehl lädt den Agenten herunter, prüft ihn, installiert ihn mit seiner systemd-Unit, registriert ihn mit dem
Installations-Token und startet ihn. Der Proxy erscheint innerhalb von Sekunden als **Online**.

- Das Installations-Token gilt 24 Stunden und wird nur einmal angezeigt. Die Konsole zeigt, bis wann es gilt. Ist es
  verloren, holen Sie mit dem Schlüssel-Knopf des Proxys ein neues (siehe
  [Das Installations-Token erneuern](#renew-the-install-token)).
- Statt des Befehls können Sie **download the same script** wählen und das Skript auf dem Proxy mit
  `sudo bash install-backdafuckup-proxy.sh` ausführen. **Install by hand instead** zeigt die einzelnen Schritte.
- Wenn Sie den Befehl mit einem neuen Token erneut ausführen, ersetzt er eine Installation.

## Einen Windows-Proxy hinzufügen {#add-a-windows-proxy}

1. Öffnen Sie **Backup Infrastructure → Backup Proxies** und wählen Sie **Add proxy**.
2. **Name:** wird in Job-Logs angezeigt.
3. Wählen Sie **Create install token**.
4. Wählen Sie **Windows**.
5. Kopieren Sie die Zeile und führen Sie sie auf diesem Server in einer als Administrator gestarteten PowerShell aus.
6. Wählen Sie **Done**.

Das Skript lädt `backdafuckup-proxy.exe` herunter, prüft es, installiert das Programm in
`%ProgramFiles%\backdafuckup Proxy`, registriert es und startet den Dienst `backdafuckup-proxy`. Statt der Zeile können
Sie **download the same script** wählen und das Skript mit
`powershell -ExecutionPolicy Bypass -File install-backdafuckup-proxy.ps1` ausführen.

Was der Agent auf dem Server ändert:
- iSCSI und MPIO: nichts. Er nutzt die vorhandenen Sessions und meldet sich nie an oder ab.
- SAN-Richtlinie: Würde die Richtlinie neue SAN-Datenträger online schalten, setzt der Agent sie auf OfflineShared, wie
  Backup-Proxys es brauchen, und schreibt das in sein Log.
- Datenträger: Er schaltet jeden Snapshot-Datenträger offline und schreibgeschützt, bevor er ihn liest. Nichts wird je
  zum Schreiben geöffnet.

Sein Log ist `%ProgramData%\backdafuckup-proxy\proxy.log`. Zum Deinstallieren führen Sie
`backdafuckup-proxy.exe uninstall` als Administrator aus; das entfernt den Dienst, den Schlüssel, das Log und das
Programm.

## Host-Agenten auf Hyper-V-Hosts {#host-agents-on-hyper-v-hosts}

Jeder Hyper-V-Host und jeder Knoten eines Failover-Clusters führt den Windows-Proxy-Agenten als seinen
[Host-Agenten](glossary.md#host-agent) aus. Er erstellt die Checkpoints der VMs des Hosts und liest und schreibt ihre
Datenträger für Backups, Restores und Instant Recoveries. Sie fügen ihn nicht mit **Add proxy** hinzu: Der Server
installiert ihn, wenn Sie den Host oder Cluster unter **Sources → Virtualization** hinzufügen, und mit
**Install host agents** dort (siehe [Host-Agenten](hyper-v.md#host-agents)).

Was der Server für jeden Host tut:
- Er meldet sich über SMB (TCP 445) mit dem Windows-Administrator an, den Sie gewählt haben (siehe
  [Konten und Berechtigungen](permissions.md#hyper-v-hosts)).
- Er fügt den Proxy des Hosts hinzu, benannt nach dem Host: der erste Teil seines Namens in Kleinbuchstaben, zum
  Beispiel `hv01` für `hv01.example.com`. Ein Proxy dieses Namens, der offline ist, wird wieder verwendet, mit einem
  neuen Installations-Token.
- Er kopiert den Agenten nach `C:\Program Files\backdafuckup Proxy` und sein Installations-Token nach
  `C:\ProgramData\backdafuckup-proxy`.
- Er legt den Dienst `backdafuckup-proxy` an und startet ihn; der Dienst läuft als lokales Systemkonto und startet mit
  Windows.
- Er wartet bis zu drei Minuten, bis der Agent verbunden ist und Hyper-V meldet.

Ein Host, dessen Agent verbunden ist, bleibt unverändert. Die Installation braucht die Server-Adresse für Agenten (siehe
[Die Server-Adresse festlegen](guest-agents.md#set-the-server-address)) und bricht ohne sie mit einer Meldung ab.

In der Liste zeigt ein Host-Agent hinter seinem Hostnamen "Hyper-V host agent" und unter **Can** **Hyper-V**.

Was ein Host-Agent auf dem Host ändert:
- SAN-Richtlinie, iSCSI- und MPIO-Einstellungen: nichts, wenn der Server ihn installiert hat.
- Fehlt das Hyper-V- oder Failovercluster-Modul für Windows PowerShell, fügt er dieses Windows-Feature einmal hinzu
  (ohne Neustart) und schreibt das in sein Log.
- Für eine Instant Recovery startet er den Microsoft iSCSI Initiator Service, wenn er beendet ist, und stellt die
  Datenträger des Restore-Points seinem eigenen Host bereit, bis die Instant Recovery endet (siehe
  [Hyper-V-Hosts](instant-recovery.md#hyper-v-hosts)).

Er aktualisiert sich selbst wie jeder Proxy (siehe [Updates](#updates)).

Um ihn stattdessen von Hand zu installieren, fügen Sie auf dem Host einen Windows-Proxy hinzu, wie in
[Einen Windows-Proxy hinzufügen](#add-a-windows-proxy) beschrieben; der Agent meldet Hyper-V von selbst. So installiert,
behandelt er die SAN-Richtlinie wie dort beschrieben. Das Installationsskript braucht `curl.exe`, das Windows Server
2016 nicht hat: Auf solchen Hosts lassen Sie den Server den Agenten installieren.

## SAN-Zugriff für Storage-Snapshots {#san-access-for-storage-snapshots}

Für [Backups aus Storage-Snapshots](storage-snapshots.md) liest der Proxy die Snapshot-LUNs des Arrays über iSCSI.

Installieren Sie unter Linux open-iscsi; alle anderen Einstellungen macht der Agent selbst. Er setzt den
iSCSI-Initiatornamen, hält LVM davon ab, Volume-Gruppen auf Snapshot-LUNs zu aktivieren, stoppt multipathd und
udisks2 und schreibt, was er geändert hat, in sein Log (`journalctl -u backdafuckup-proxy`).

```bash
sudo apt install open-iscsi                 # Debian, Ubuntu
sudo dnf install iscsi-initiator-utils      # RHEL and similar
```

Bis alles bereit ist, zeigt der Proxy **SAN:** mit der Zahl der fehlenden Einstellungen, und seine Zeile listet jede
davon mit dem, was zu tun ist. Eine Maschine, die selbst Multipath-Geräte nutzt, bekommt keinen SAN-Zugriff.

Verbinden Sie unter Windows die iSCSI-Sessions zu den Arrays wie für deren andere LUNs.

Auf jedem Proxy mit SAN-Zugriff erscheint der iSCSI-Initiatorname unter der Zeile des Proxys. Kopieren Sie ihn auf
jedem Array in das Host-Objekt des Proxys (siehe [Den Proxys Zugriff geben](storage-systems.md#give-the-proxies-access))
und lassen Sie den Proxy die iSCSI-Adressen des Arrays erreichen (TCP 3260).

## Repository-Datenträger {#repository-disks}

Ein Proxy kann eine LUN Ihres Speichers zu einem Datenträger für Repositories machen, sodass sich niemand am Proxy
anmelden muss: ein [Repository-Datenträger](glossary.md#repository-disk). Das funktioniert auf Linux- und
Windows-Proxys, die in ihrer Spalte **Can** **Repository disks** zeigen. Installieren Sie auf einem Linux-Proxy zuerst
open-iscsi.

### Einen Repository-Datenträger vorbereiten {#prepare-a-repository-disk}

1. Legen Sie auf Ihrem Speicher ein iSCSI-Target mit einer leeren LUN an und lassen Sie nur den Initiator dieses Proxys
   zu. Der Initiatorname erscheint unter der Zeile des Proxys.
2. Wählen Sie unter **Backup Proxies** den Knopf **Repository disks** des Proxys.
3. Das Vorbereiten von Datenträgern ist standardmäßig aus. Wählen Sie **Allow**, lesen Sie die Meldung und wählen Sie
   erneut **Allow**.
4. Geben Sie das **Target (IQN)** und die **Portal(s)** ein (eine Adresse oder Adresse:Port; mehrere durch Kommas
   getrennt).
5. Wählen Sie **List the target's LUNs**. Der Proxy meldet sich an und listet die LUNs. Nur eine leere LUN lässt sich
   wählen: kein Dateisystem und keine Partitionstabelle, nicht in Benutzung, nichts in ihrem ersten und letzten MiB. Bei
   den anderen steht, warum nicht.
6. Wählen Sie die LUN.
7. **Name:** bis zu 12 Zeichen, a bis z, 0 bis 9 und Bindestriche.
8. Wählen Sie **Show what it will do**. Die Konsole listet jeden Befehl und jede Datei; noch wird nichts geändert.
9. Tippen Sie die letzten 6 Zeichen der Seriennummer der LUN ein und wählen Sie **Prepare the disk**.

Der Agent prüft noch einmal, dass die LUN leer ist, bereitet sie vor und startet neu (der Proxy ist etwa eine Minute
weg).
- Unter Linux meldet er sich bei jedem Start am Target an, legt eine Partition mit einem XFS-Dateisystem an und hängt
  sie unter `/srv/backdafuckup/<name>` ein.
- Unter Windows hält er die Session zum Target über Neustarts hinweg, schaltet den Datenträger online, legt eine
  Partition mit ReFS an (NTFS auf Client-Editionen und vor Windows Server 2019) und gibt ihr den höchsten freien
  Laufwerksbuchstaben.

Legen Sie dann ein Repository darauf an: **Backup Infrastructure → Repositories**, **Add repository**, unter **On** den
Proxy, und wählen Sie den Chip des Datenträgers (siehe
[Ein Repository auf einem Backup-Proxy hinzufügen](repositories.md#add-a-repository-on-a-backup-proxy)).

Bricht eine Vorbereitung auf halbem Weg ab, ist die LUN nicht mehr leer und wird von da an abgelehnt. Löschen Sie sie
auf dem Speicher (oder mit `sudo wipefs -a` auf dem Proxy), bevor Sie es erneut versuchen.

### Wenn der Speicher nicht erreichbar ist {#when-the-storage-is-unreachable}

Die Zeile des Proxys zeigt seine Repository-Datenträger in der Spalte **Can**; der Bereich **Repository disks** zeigt
für jeden Datenträger Einhängepunkt, Größe, freien Platz und Zustand.

- Solange die LUN nicht antwortet, warten Lese- und Schreibzugriffe bis zu 10 Minuten: Ein Neustart oder Update des NAS
  pausiert ein Backup nur.
- Dauert es länger, schlägt das Backup mit einem E/A-Fehler fehl, und das Dateisystem wird heruntergefahren. Der
  Datenträger zeigt dann das Problem, und seine Repositories sind mit dem Grund offline. Der Alarm
  *BackdafuckupRepositoryDiskDown* löst nach 10 Minuten aus (siehe [Monitoring mit Prometheus](monitoring.md)).
- Sobald die LUN wieder antwortet, hängt ein Linux-Proxy den Datenträger von selbst wieder ein.

### Einen Repository-Datenträger entfernen {#remove-a-repository-disk}

1. Entfernen Sie zuerst die Repositories auf dem Datenträger (siehe
   [Ein Repository aus der Konsole entfernen](repositories.md#remove-a-repository-from-the-console)).
2. Wählen Sie im Bereich **Repository disks** des Proxys **Remove…** neben dem Datenträger.
3. Wählen Sie **Show what it will do** und lesen Sie die Schritte.
4. Tippen Sie den Namen des Datenträgers ein und wählen Sie **Remove the disk**.

Der Datenträger wird ausgehängt (unter Windows: offline geschaltet) und beim Start nicht mehr verbunden. Auf die LUN
wird nichts geschrieben: Ihre Daten bleiben dort, und die LUN gilt als nicht leer, wenn Sie sie erneut vorbereiten.
**Do not allow preparing disks** schaltet die Erlaubnis wieder aus.

## Repositories auf einem Proxy {#repositories-on-a-proxy}

Ein Proxy, der ein Repository hält, schreibt die Backups selbst, wann immer er die Datenträger lesen kann:
vSphere-Datenträger, die ihm per HotAdd angehängt werden, Datenträger auf einem Array-Snapshot, der ihm bereitgestellt
wird, und XCP-ng-Datenträger, die er über NBD liest. Ihre Daten laufen nicht über den Backup-Server; das Session-Log
sagt das. Sonst liest der Server die Datenträger und sendet nur die Daten, die dem Repository fehlen.
Der Host-Agent auf einem Hyper-V-Host liest die Datenträger seiner VMs selbst: Er schreibt sie in ein Repository, das
er hält, oder sendet sie an den Proxy, der es hält.

Netzwerk-Ports dafür:
- XCP-ng-Datenträger über NBD: Der Proxy braucht eine Route ins NBD-Netzwerk des Pools, TCP 10809. Erreicht er dort
  keinen Host, liest ein anderer Proxy oder der Server den Datenträger.
- Von Proxy zu Proxy: Wenn ein Proxy einen Datenträger liest und ein anderer Proxy das Repository hält, schreibt der
  lesende Proxy direkt in den Daten-Port des anderen Proxys, TCP 9556. Der Port ist nur offen, solange der Proxy
  Repositories hält. Unter Windows fügt der Agent eine Firewall-Regel dafür hinzu; unter Linux öffnet er den Port in
  ufw oder firewalld, wenn eines davon aktiv ist. Ist der Port nicht erreichbar, gehen die Daten über den Server.
- Von Computern: Der Agent auf einem Computer, dessen Job in ein Repository auf dem Proxy schreibt, sendet seine Daten
  an denselben Port, TCP 9556 (siehe [Physische Computer](computers.md#repository-on-a-backup-proxy)). Erreicht der
  Computer ihn nicht, gehen die Daten über den Server.
- Von Host-Agenten auf Hyper-V-Hosts: Ein Host-Agent, der eine VM liest, sendet ihre Datenträger an den Daten-Port des
  Proxys, der das Repository hält, TCP 9556. Das kann auch ein anderer Knoten desselben Clusters sein. Ist der Port
  nicht erreichbar, gehen die Daten über den Server.

Der Agent des Proxys aktualisiert sich nur, solange keines seiner Repositories in Benutzung ist. Repositories auf einem
Proxy legen Sie an, wie in
[Ein Repository auf einem Backup-Proxy hinzufügen](repositories.md#add-a-repository-on-a-backup-proxy) beschrieben.

## Welchen Proxy ein Job nutzt {#which-proxy-a-job-uses}

Ein vSphere-Job nutzt einen verbundenen Proxy, dessen VM eingeschaltet ist, einen freien SCSI-Platz hat und alle
Datastores der VM sieht. Er bevorzugt den Proxy, der das Repository des Jobs hält, dann einen auf dem Host der VM, dann
einen in ihrem Cluster, dann den mit den wenigsten angehängten Datenträgern. Das Session-Log nennt den Proxy und warum
andere nicht genutzt wurden.

Ein Hyper-V-Job liest jede VM über den Host-Agenten des Hosts, auf dem sie läuft; zu wählen ist nichts.

Ein XCP-ng-Job liest nur dann über einen Proxy, wenn sein Repository auf einem liegt: Dieser Proxy liest die Datenträger
über NBD, wenn er das NBD-Netzwerk des Pools erreicht (siehe [Repositories auf einem Proxy](#repositories-on-a-proxy));
sonst liest der Server sie.

Um für einen vSphere-Job selbst zu wählen, stellen Sie im Abschnitt **Transport and performance** des Jobs
**Backup proxies** ein. Ist keiner gewählt (**Automatic**), wählt der Job wie oben; mit einer Liste lesen nur diese
Proxys seine Datenträger.

Um einen Proxy nur bestimmten Jobs vorzubehalten, wählen Sie seinen Knopf **Only when named** und bestätigen Sie mit
**Only when named**. Jobs und Restores, die automatisch wählen, lassen ihn dann aus; er liest Datenträger nur für Jobs,
die ihn in ihrer Liste nennen. Repositories und Tape-Laufwerke, die er hält, bedient er wie zuvor. Der Proxy zeigt
„only when named“. Wählen Sie den Knopf erneut, damit die automatische Auswahl ihn wieder nutzt.

## Tape-Laufwerke an einem Proxy {#tape-drives-on-a-proxy}

Eine Library, die an der Maschine eines Proxys angeschlossen ist, bedient der Proxy-Agent; dort ist kein Tape-Agent
nötig.

1. Wählen Sie den Knopf **Tape on** des Proxys, lesen Sie die Meldung und wählen Sie **Tape on**.
2. Öffnen Sie **Storage Hardware → Tape**, wählen Sie **Add library** und scannen Sie den Proxy als Host.

Tape ist standardmäßig aus; solange es nicht an ist, rührt der Agent kein Tape-Gerät an. Ein Laufwerk oder Wechsler,
den backdafuckup nutzt, kann nicht gleichzeitig von anderer Software genutzt werden. Auf einem Linux-Proxy mit
eingeschaltetem Tape verbindet der Knopf **iSCSI tape library** die Targets einer virtuellen Tape-Library oder einer
iSCSI-Bridge. Siehe [Tape](tape.md).

## Updates {#updates}

Nach einem Update des Backup-Servers aktualisiert sich jeder Proxy selbst, wenn er sich verbindet und keinen
Datenträger offen hat. Die Spalte **Version** zeigt die Version des Agenten. Ein Host-Agent auf einem Hyper-V-Host
aktualisiert sich ebenso, aber nicht, solange eine Instant Recovery von ihm läuft; er aktualisiert sich, sobald die VM
migriert oder die Instant Recovery gestoppt ist.

Unter Linux wird eine geänderte systemd-Unit so nicht installiert. Wenn die Versionshinweise eine nennen, kopieren Sie
sie auf den Proxy und führen Sie dann aus:

```bash
sudo systemctl daemon-reload && sudo systemctl restart backdafuckup-proxy
```

## Den Agenten neu starten {#restart-the-agent}

Wählen Sie den Neustart-Knopf des Proxys (sein Tooltip ist „Restart agent“) und bestätigen Sie mit **Restart**. Der
Agent beendet sich, und sein Dienst (systemd oder der Windows-Dienst) startet ihn wieder; er verbindet sich innerhalb
von Sekunden erneut. Der Knopf erscheint bei verbundenen Proxys. Sie brauchen die Rolle Administrator.

Der Agent lehnt ab, solange Sessions Datenträger auf dem Proxy offen haben, ein Repository darauf in Benutzung ist,
eines seiner Tape-Laufwerke belegt ist oder, auf einem Hyper-V-Host, eine Instant Recovery von ihm läuft; die Meldung
sagt, was davon. Starten Sie ihn neu, wenn das beendet ist.

Ein Neustart ist selten nötig. Der Server fragt jeden verbundenen Proxy jede Minute nach seinen Adressen und
Netzwerkschnittstellen, sodass eine auf dem Proxy hinzugefügte oder geänderte Netzwerkkarte innerhalb einer Minute in
der Spalte **Addresses** erscheint und für die Wahl von Proxy und Adresse sowie für die Datenpfad-Ansicht zählt.

## Das Installations-Token erneuern {#renew-the-install-token}

Verwenden Sie ein neues Installations-Token, wenn Sie den Agenten erneut installieren (eine neue Maschine, ein
verlorener Schlüssel) oder wenn das Token abgelaufen ist, bevor es verwendet wurde.

1. Wählen Sie den Schlüssel-Knopf des Proxys.
2. Bestätigen Sie bei einem registrierten Proxy mit **New token**. Sein aktueller Schlüssel funktioniert sofort nicht
   mehr, und die Repositories, die er hält, sind offline, bis er sich erneut registriert.
3. Führen Sie den neuen Befehl auf dem Proxy aus, wie beim Anlegen.

Für einen Host-Agenten auf einem Hyper-V-Host wählen Sie stattdessen **Install host agents** unter
**Sources → Virtualization**: Das gibt einem Host-Agenten, der offline ist, ein neues Token und installiert ihn erneut.

## Einen Proxy entfernen {#remove-a-proxy}

1. Entfernen Sie die Repositories, die der Proxy hält, und die Libraries, die ihn nutzen, und dann seine
   Repository-Datenträger.
2. Wählen Sie den Knopf **Remove** des Proxys und bestätigen Sie mit **Remove**. Sein Agent kann sich nicht mehr
   verbinden. Die Konsole lehnt ab, solange der Proxy Datenträger für eine laufende Session offen hat.
3. Deinstallieren Sie den Agenten auf der Maschine. Führen Sie unter Windows `backdafuckup-proxy.exe uninstall` aus.
   Unter Linux:

   ```bash
   sudo systemctl disable --now backdafuckup-proxy
   sudo rm -rf /opt/backdafuckup-proxy /etc/backdafuckup-proxy \
     /etc/systemd/system/backdafuckup-proxy.service /etc/systemd/system/backdafuckup-proxy.service.d
   sudo systemctl daemon-reload
   ```

Eine [verwaltete Proxy-VM](vsphere.md#managed-proxy-vms) braucht nichts davon: **Remove** schaltet ihre VM im vCenter aus
und löscht sie ebenfalls.

Ein Host-Agent auf einem Hyper-V-Host bleibt, wenn Sie seine Hyper-V-Verbindung entfernen. Ohne ihn lassen sich die VMs
seines Hosts nicht mehr sichern oder wiederherstellen; entfernen Sie ihn nur, wenn der Host aus backdafuckup herausgeht.
Das Programm liegt in `C:\Program Files\backdafuckup Proxy`.

## Wenn ein Proxy offline ist {#when-a-proxy-is-offline}

- Prüfen Sie den Dienst auf dem Proxy: `journalctl -u backdafuckup-proxy` unter Linux,
  `%ProgramData%\backdafuckup-proxy\proxy.log` unter Windows. Das Log nennt die Serveradresse und den Fehler.
- Prüfen Sie, ob der Proxy den Backup-Server auf TCP 9555 erreicht.
- **Last contact** zeigt, wann und von welcher Adresse sich der Proxy zuletzt verbunden hat.

vSphere-Backups, die den Proxy brauchen, nutzen einen anderen, der dieselben Datastores sieht, oder schlagen fehl. Ein
Hyper-V-Host oder -Cluster braucht den Host-Agenten jedes Hosts: Solange einer offline ist, schlagen seine Backups,
Restores und neuen Scans fehl und nennen die Knoten ohne Agenten. Eine Instant Recovery braucht nur den Agenten des
Hosts, auf dem sie läuft. Siehe auch [Fehlerbehebung](troubleshooting.md).
