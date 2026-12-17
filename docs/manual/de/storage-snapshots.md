---
audience: [administrator]
group: back-up
order: 25
translated-from: ac4d8015e0ae
---
# Backup aus Storage-Snapshots

Für VMs auf einem HPE Alletra MP (B10000) kann ein Backup-Job die Datenträger aus einem Snapshot des Arrays
([Array-Snapshot](glossary.md#array-snapshot)) statt aus dem VM-Snapshot lesen. Der VM-Snapshot wird trotzdem gemacht,
mit Gastverarbeitung wie üblich. Dann macht das Array einen Snapshot des Volumes, und der VM-Snapshot wird gelöscht,
*bevor* die Datenträger gelesen werden. Der VM-Snapshot besteht Sekunden statt für das ganze Backup: Es sammeln sich
weniger geänderte Daten in ihm an, und er ist schnell gelöscht.

Es funktioniert für:
- XCP-ng-LVM-Speicher über iSCSI oder Fibre Channel (LVHD);
- vSphere-VMFS6-Datastores.

Für beide liest backdafuckup das Layout auf der LUN selbst: nur lesend, ohne etwas zu aktivieren oder einzuhängen. Diese
Reader sind experimentell. Sie werden nur verwendet, wenn Sie sie für das Storage-System einschalten, und jeder Lauf
prüft sie.

Sie brauchen die Rolle Administrator.

## Was Sie brauchen {#what-you-need}

1. Das Array als Storage-System. Es braucht ein Konto mit der Rolle edit in einer Domain, die die Volumes enthält, und
   die Lizenz Virtual Copy. Fügen Sie es unter **Storage Hardware → Storage Systems** hinzu (siehe
   [Storage-Systeme](storage-systems.md)).
2. Die Volumes eingeschaltet. Schalten Sie in der Liste der Volumes des Storage-Systems **Use** für jedes Volume ein,
   von dem Backups Snapshots machen dürfen. Ein Volume lässt sich nur verwenden, wenn ein Datastore oder Storage
   Repository genau auf dieser LUN liegt.
3. Die experimentellen Reader eingeschaltet. Schalten Sie in den **Options** des Storage-Systems **Experimental readers:
   XCP-ng LVM storage (LVHD) and vSphere VMFS6 datastores** ein und wählen Sie **Save options**. Solange das aus ist,
   nutzen Backups das Array nicht, egal welche Volumes eingeschaltet sind.
4. Einen Backup-Proxy mit SAN-Zugang: einen Linux-Proxy mit installiertem `open-iscsi` und einem Netzwerkweg zu den
   iSCSI-Adressen des Arrays (TCP 3260) oder einen Windows-Server, dessen iSCSI-Sessions zum Array verbunden sind. Der
   Linux-Agent nimmt seine SAN-Einstellungen selbst vor; **Backup Infrastructure → Backup Proxies** listet, was noch
   fehlt. Siehe [Backup-Proxys](proxies.md).
5. Ein Host-Objekt für den Proxy. Das Array stellt einen Snapshot nur einem Host-Objekt bereit, das den
   iSCSI-Initiatornamen des Proxys nennt, in der Domain der Volumes. **Proxy access (iSCSI)** am Storage-System zeigt für
   jeden Proxy, ob es eines gibt; **Create host object…** legt es an, nachdem es die Änderung gezeigt hat.

Für Volumes, die synchron auf ein zweites Array repliziert werden (HPE Peer Persistence), fügen Sie *beide* Arrays als
Storage-Systeme hinzu und schalten das Volume auf beiden ein; jedes listet es als **primary** oder **secondary**.
Snapshots werden nur auf dem Array gemacht, auf dem das Volume primary ist, und der Proxy braucht auf beiden Arrays ein
Host-Objekt. Ist nur die Seite secondary bekannt, wird die VM wie üblich aus ihrem VM-Snapshot gelesen, und das Log
sagt, warum.

## In einem Job einschalten {#turn-it-on-in-a-job}

1. Öffnen Sie **Backup Jobs** und wählen Sie den Stift-Knopf des Jobs (**Edit**).
2. Gehen Sie zum Schritt **Storage and processing** und öffnen Sie den Abschnitt **Transport and performance**.
3. Schalten Sie **Backup from storage snapshots** ein.
4. Um Gruppen klein zu halten, haken Sie **Limit VMs per array snapshot to** an und geben Sie die Zahl der VMs ein.
5. Entscheiden Sie über **Failover to standard backup** (standardmäßig an).
6. Wählen Sie im Schritt **Summary** **Save job**.

VMs, deren Datenträger alle auf eingeschalteten Volumes liegen, werden aus Array-Snapshots gelesen. Jede andere VM wird
wie üblich gelesen (über NBD unter XCP-ng, über HotAdd unter vSphere); das Session-Log sagt, warum.

**Limit VMs per array snapshot to:** Standardmäßig teilen sich alle VMs des Jobs auf demselben Volume einen
Array-Snapshot. Ihre VM-Snapshots werden nacheinander gemacht, dann der Array-Snapshot, dann werden alle VM-Snapshots
gelöscht. Je mehr VMs sich einen teilen, desto länger wartet der erste VM-Snapshot auf den letzten. Mit einem Limit
werden die VMs eines Volumes in Gruppen dieser Größe aufgeteilt, jede mit ihrem eigenen Array-Snapshot.

**Failover to standard backup:** Wenn das Lesen einer VM aus dem Array-Snapshot fehlschlägt (der Array-Snapshot, die
Anmeldung des Proxys, die Datenträger auf der LUN, der Prüfmodus, das frühe Löschen des VM-Snapshots), wird die VM wie
üblich aus ihrem VM-Snapshot gelesen. Ist es ausgeschaltet, schlägt eine solche VM stattdessen fehl, und die
Wiederholungen des Jobs versuchen es erneut; ein VM-Snapshot bleibt dann nie für ein ganzes Backup bestehen. VMs, die
nicht auf einem eingeschalteten Volume liegen, werden in beiden Fällen wie üblich gelesen.

Der Job wählt den Proxy mit SAN-Zugang selbst, zuerst den, der sein Repository hält.

## Wie ein Backup abläuft {#how-a-backup-runs}

Vor seinem ersten VM-Snapshot ermittelt der Job, wo die Datenträger jeder VM liegen. VMs, deren Datenträger auf
denselben eingeschalteten Volumes eines Storage-Systems liegen, bilden eine Gruppe. Das Session-Log listet die Gruppen
und jede andere VM mit dem Grund, warum sie aus ihrem VM-Snapshot gelesen wird. Für jede Gruppe:

1. Der Job macht die VM-Snapshots, mit Gastverarbeitung, und merkt sich die seit dem vorigen Backup geänderten Blöcke.
2. Das Array macht je Volume einen schreibgeschützten Snapshot namens `bdfu-…`, mit einem Ablaufdatum.
3. Das Array stellt den Snapshot dem Host-Objekt des Proxys bereit; der Proxy meldet sich an und öffnet die LUN nur
   lesend.
4. backdafuckup findet jeden Datenträger auf der LUN und vergleicht ihn mit dem, was XCP-ng oder vCenter meldet. Jede
   Abweichung hält die VM auf dem normalen Weg.
5. Im Prüfmodus wird zusätzlich eine Stichprobe jedes Datenträgers mit dem VM-Snapshot verglichen.
6. Die VM-Snapshots werden gelöscht; ihre Änderungsverfolgung bleibt für das nächste inkrementelle Backup. Die
   Datenträger werden aus dem Array-Snapshot gelesen.
7. Wenn die letzte VM der Gruppe fertig ist, schließt der Proxy die LUN, die Bereitstellung wird entfernt und der
   Array-Snapshot gelöscht.

Während eine Gruppe gelesen wird, macht der Job die VM-Snapshots der nächsten Gruppe. **Batch window (s)** des
Storage-Systems ist, wie lange eine Gruppe auf den Snapshot ihrer nächsten VM wartet. **Snapshot expiry (hours)** ist,
wann das Array einen vergessenen Snapshot selbst löscht; während ein Snapshot gelesen wird, wird sein Ablauf nach hinten
verschoben.

## Prüfungen und der Prüfmodus {#checks-and-the-verify-mode}

Die ersten Backups je Reader und Storage-System laufen im Prüfmodus (**Verify runs**, standardmäßig 5): Bereiche jedes
Datenträgers werden aus dem Array-Snapshot und aus dem VM-Snapshot gelesen und verglichen. Der Prüfmodus beginnt erneut,
wenn ein Server-Update eine neue Version eines Readers bringt. Unter vSphere wird er außerdem je ESXi-Version geführt:
Ein Datastore, den eine ESXi-Version geschrieben hat, die der Reader noch nicht geprüft hat (nach einem ESXi-Update oder
bei einem zweiten Cluster auf demselben Array), wird für sich geprüft, und das Log sagt das.

Jedes inkrementelle Backup vergleicht außerdem Bereiche, die die Änderungsverfolgung als unverändert meldet, mit dem
vorigen Restore-Point.

> [!WARNING]
> Jede Abweichung schaltet den Reader für dieses Storage-System aus. Eine Abweichung im Prüfmodus schickt die VM zu ihrem
> VM-Snapshot, der noch besteht. Eine Abweichung in den unveränderten Bereichen lässt das Backup dieser VM fehlschlagen,
> da ihr VM-Snapshot weg ist, und es wird kein Restore-Point behalten. Melden Sie einen solchen Fall mit dem
> Session-Log.

**Storage Hardware → Storage Systems** zeigt den Reader dann als ausgeschaltet, mit dem Grund, und ein Alarm wird
ausgelöst (siehe [Monitoring mit Prometheus](monitoring.md)). VMs auf diesem Speicher werden aus ihren VM-Snapshots
gelesen, bis Sie **Turn back on** wählen. Der Prüfmodus beginnt dann erneut.

## vSphere-Datastores {#vsphere-datastores}

- Gelesen wird der Datenträger unter dem VM-Snapshot, den der Host für Schreibzugriffe geschlossen hat, als er den
  Snapshot machte. Der Array-Snapshot wartet nach dem letzten VM-Snapshot mindestens **Gap after VM snapshot (s)** des
  Storage-Systems, damit der Host die Blockzuordnung des Datenträgers geschrieben hat.
- Der Reader wird erst ab dem zweiten Backup eines Datenträgers verwendet, damit jeder Lauf gegen den vorigen
  Restore-Point geprüft wird.
- Das erste Backup eines Datenträgers, der Vergleich im Prüfmodus und die unten genannten Datenträger werden über HotAdd
  gelesen. Hat der Job nur einen SAN-Proxy auf einem physischen Server, schalten Sie für die vCenter-Verbindung die
  [verwalteten Proxy-VMs](vsphere.md#managed-proxy-vms) ein: Der Server stellt dann eine Proxy-VM im vCenter bereit, die diese Datenträger liest, und der
  SAN-Proxy liest alle anderen. Oder geben Sie dem Job zusätzlich einen Proxy, der eine VM des vCenters ist.
- Diese Datenträger werden abgelehnt und über HotAdd gelesen, und das Log nennt den Grund: ein Datenträger, den ein Host
  noch zum Schreiben geöffnet hatte (zum Beispiel ein unabhängiger Datenträger), ein Raw Device Mapping, ein
  verschlüsselter Datenträger oder einer mit einem anderen I/O-Filter, ein Datastore, der nicht VMFS6 ist oder auf
  mehreren LUNs liegt, eine Snapshot-Kette, die den Datastore verlässt, oder ein Layout, das der Reader nicht geprüft hat.

## Überreste {#leftovers}

backdafuckup vermerkt jedes Objekt, das es auf dem Array anlegt, bevor es dieses anlegt. Nach einem Absturz entfernt die
Bereinigung die Bereitstellungen, dann die Snapshots, dann die VM-Snapshots. Alle zehn Minuten sucht der Server
außerdem auf dem Array nach eigenen Objekten, die kein Eintrag nennt, und entfernt die, die älter als zwei Stunden sind.
Er entfernt ein Objekt nur, wenn das Array bestätigt, dass es zu backdafuckup gehört: der Name `bdfu-`, die ID des
Servers im Kommentar, ein Snapshot eines vermerkten Volumes, nirgends sonst bereitgestellt. Nichts anderes auf dem Array
wird je geändert, und das eigene Ablaufdatum des Arrays entfernt einen vergessenen Snapshot in jedem Fall.

**Objects of this server on the array** am Storage-System listet, was jetzt dort ist und wie es entfernt wird.
