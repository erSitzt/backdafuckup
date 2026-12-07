---
audience: [administrator]
group: administration
order: 30
translated-from: 335d5e97f24e
---
# Storage-Systeme

Für [Backups aus Storage-Snapshots](storage-snapshots.md) macht backdafuckup direkt nach dem VM-Snapshot einen Snapshot
des Volumes des Storage-Arrays, entfernt den VM-Snapshot innerhalb von Sekunden und liest die Datenträger über einen
[Backup-Proxy](glossary.md#backup-proxy) aus dem Array-Snapshot. Dieses Kapitel zeigt, wie Sie ein Array verbinden und
vorbereiten. Wie Jobs es nutzen, steht in [Backup aus Storage-Snapshots](storage-snapshots.md).

Dieses Kapitel ist für Administratoren. Sie brauchen:
- die Rolle Administrator (Operatoren können die Verbindung testen und die Volume-Liste aktualisieren);
- ein Storage-Array eines [unterstützten Typs](#supported-types);
- einen Backup-Proxy mit SAN-Zugriff (siehe
  [SAN-Zugriff für Storage-Snapshots](proxies.md#san-access-for-storage-snapshots)).

## Unterstützte Typen {#supported-types}

Jedes Storage-System hat einen Typ. Sie wählen ihn beim Hinzufügen des Systems, und die Liste zeigt ihn neben dem
Namen. Der Typ bestimmt, wie der Server mit dem Array spricht und welchen Speicher darauf Backups aus Array-Snapshots
lesen können.

| Typ | Management-API | Konto | Speicher, den Backups aus Snapshots lesen |
|---|---|---|---|
| HPE Alletra Storage MP B10000 | WSAPI, Port 443 | **WSAPI user** mit der Rolle *edit* | XCP-ng-LVM-Speicher über iSCSI oder Fibre Channel; vSphere-VMFS-6-Datastores |

Weitere Typen sind geplant. Die Abschnitte unten beschreiben die HPE Alletra MP.

## Was das Array braucht {#what-the-array-needs}

- Ein Konto für seine WSAPI mit der Rolle *edit* in einer Domäne, die die Volumes enthält. Weitere Rechte sind nicht
  nötig. Die Konsole warnt, wenn das Konto das Array lesen, aber keine Snapshots machen, bereitstellen oder löschen
  darf.
- Eine Snapshot-Lizenz (Virtual Copy oder eine Lizenz, die alle Funktionen umfasst). Die Konsole zeigt eine Warnung,
  wenn das Array keine auflistet oder sie abgelaufen ist.
- Unterstützter Speicher: XCP-ng-LVM-Speicher über iSCSI oder FC (LVHD) und vSphere-VMFS6-Datastores. Jedes
  Storage-Repository und jeder Datastore muss auf genau einem Volume des Arrays liegen.
- Ein Host-Objekt für jeden Proxy, das den iSCSI-Initiatornamen des Proxys nennt (siehe
  [Den Proxys Zugriff geben](#give-the-proxies-access)).

backdafuckup macht nur von Volumes Snapshots, die Sie einschalten, benennt alles, was es anlegt, `bdfu-…` mit seiner
eigenen ID im Kommentar und ändert oder löscht nie etwas anderes auf dem Array.

## Ein Storage-System hinzufügen {#add-a-storage-system}

1. Öffnen Sie **Storage Hardware → Storage Systems** und wählen Sie **Add storage system**.
2. Wählen Sie den **Type**. Die Zeile darunter nennt den Speicher, den Backups aus seinen Snapshots lesen können.
3. Geben Sie die Management-Adresse des Arrays in **Host name or IP address** ein, zum Beispiel `192.0.2.20`. **Port**
   ist der Port des Typs (443).
4. Wählen Sie **Next**. Die Konsole zeigt das Zertifikat des Arrays.
5. Vergleichen Sie den SHA-256 des Zertifikats mit dem, den Ihr Browser für die Management-Oberfläche des Arrays zeigt.
   Wählen Sie dann **Trust certificate**.
6. **Name:** ein Name für das Array in der Konsole.
7. Das Konto des Arrays und sein **Password**. Das Feld ist nach dem Konto des Typs benannt, zum Beispiel
   **WSAPI user**.
8. Wählen Sie **Connect and add**.

Die Konsole meldet sich an, liest die Volumes des Arrays und findet die Datastores und Storage-Repositories darauf
anhand ihrer WWN. Sie zeigt, wie viele Volumes mit einem Datastore oder Storage-Repository sie gefunden hat.

## Volumes einschalten {#turn-on-volumes}

Backups machen nur von eingeschalteten Volumes Snapshots.

1. Schalten Sie in der Liste **Volumes** des Arrays **Use** für ein Volume ein. Nur Volumes mit einem Datastore oder
   Storage-Repository lassen sich einschalten.
2. Lesen Sie die Meldung und wählen Sie **Turn on**.

Öffnen Sie dann **Options**, schalten Sie **Experimental readers** ein und wählen Sie **Save options**. Ohne diese
Einstellung nutzen Backups das Array überhaupt nicht, egal welche Volumes eingeschaltet sind.

Die Zeile unter dem Namen des Arrays sagt, ob Backups es jetzt nutzen, und wenn nicht, warum: Die Reader sind aus, kein
Volume ist eingeschaltet, oder das Konto darf keine Snapshots machen.

**Refresh mapping** liest die Volumes und ihre Datastores erneut, zum Beispiel nachdem Sie einen Datastore angelegt
haben. Dafür brauchen Sie die Rolle Operator.

## Den Proxys Zugriff geben {#give-the-proxies-access}

Das Array stellt jeden Snapshot nur einem Host-Objekt bereit, nie einem Host-Set. Jeder Proxy, der Snapshots liest,
braucht auf dem Array ein [Host-Objekt](glossary.md#host-object), das:
- den iSCSI-Initiatornamen des Proxys nennt (er erscheint unter **Backup Proxies** unter der Zeile des Proxys);
- die Persona Generic-ALUA hat, die HPE für Linux-Hosts nennt;
- in der Domäne der Volumes liegt oder in einem Domänen-Set, das sie enthält.

**Proxy access (iSCSI)** zeigt für jeden Proxy seinen Initiatornamen, das Host-Objekt, das ihn nennt (mit Persona und
Domäne), und ob der Proxy die iSCSI-Adressen des Arrays auf TCP-Port 3260 erreicht. Ein Proxy, der keine davon
erreicht, braucht eine Netzwerkschnittstelle im iSCSI-Netzwerk des Arrays oder eine Route dorthin.

### Ein Host-Objekt anlegen {#create-a-host-object}

Legen Sie das Host-Objekt selbst auf dem Array an, oder lassen Sie es die Konsole anlegen:

1. Wählen Sie in **Proxy access (iSCSI)** in der Zeile des Proxys **Create host object…**.
2. Der Dialog liest zuerst das Array: dass noch kein Host-Objekt den Initiator nennt, dass der Name frei ist, und die
   Domäne der eingeschalteten Volumes.
3. Prüfen Sie **Host object name** (bis zu 31 Buchstaben, Ziffern, `.`, `-` oder `_`) und **Domain**. Wenn Sie sie
   ändern, wählen Sie **Show the changes for this name and domain**.
4. Lesen Sie, was geändert würde: den Aufruf der REST-API des Arrays und dieselbe Änderung als Zeile für die CLI des
   Arrays.
5. Wählen Sie **Create on the array**.

Vor Schritt 5 ändert sich nichts auf dem Array. Das Anlegen braucht ein Konto mit der Rolle *edit*; mit einem Konto,
das das Array nur lesen darf, führen Sie stattdessen die CLI-Zeile als Administrator des Arrays aus. backdafuckup
ändert oder entfernt nie Host-Objekte. Um eines später zu entfernen, sobald kein Backup es mehr nutzt, führen Sie die
Zeile aus, die der Dialog unter „To remove it later“ zeigt.

## Replizierte Volumes {#replicated-volumes}

Ein synchron auf ein zweites Array repliziertes Volume (HPE Peer Persistence) hat auf beiden Arrays dieselbe WWN, und
die Hosts sehen es über beide.

1. Fügen Sie beide Arrays als Storage-Systeme hinzu.
2. Schalten Sie das Volume auf beiden Arrays ein. Jedes Array listet es als *primary* oder *secondary*.
3. Geben Sie jedem Proxy auf beiden Arrays ein Host-Objekt.

Snapshots werden nur auf dem Array gemacht, das die primäre Seite des Volumes hält. Nach einer Umschaltung wird die
Seite vor jedem Snapshot erneut geprüft; **Refresh mapping** aktualisiert, was die Konsole zeigt. Ist nur das sekundäre
Array bekannt, wird die VM wie gewohnt aus ihrem VM-Snapshot gelesen, und das Session-Log sagt, warum.

## Optionen {#options}

Öffnen Sie **Options** im Bereich des Arrays, ändern Sie die Werte und wählen Sie **Save options**.

| Option | Was sie bewirkt | Voreinstellung |
|---|---|---|
| **Snapshot expiry (hours)** | Das Array entfernt einen vergessenen Snapshot nach dieser Zeit von selbst. | 6 |
| **Batch window (s)** | Wie lange eine Gruppe von VMs auf den Snapshot ihrer nächsten VM wartet, damit ein Array-Snapshot sie alle bedient. 0: Jede VM bekommt ihren eigenen Array-Snapshot. | 60 |
| **Verify runs** | Die ersten Backups pro Reader vergleichen zusätzlich eine Stichprobe jedes Datenträgers mit dem VM-Snapshot. | 5 |
| **Gap after VM snapshot (s)** | Der Array-Snapshot wartet so lange nach dem letzten VM-Snapshot, damit die Hosts fertig geschrieben haben (vSphere). | 2 |
| **Experimental readers: XCP-ng LVM storage (LVHD) and vSphere VMFS6 datastores** | Lässt Backups die Datenträger aus Array-Snapshots lesen. Aus: Backups nutzen dieses Array nicht. | aus |

Die Reader sind experimentell, weil backdafuckup das Layout auf der LUN selbst liest, schreibgeschützt. Jeder
Datenträger wird mit dem abgeglichen, was XCP-ng oder vCenter meldet, bevor der VM-Snapshot entfernt wird. Jedes
inkrementelle Backup vergleicht Bereiche, die die Änderungsverfolgung als unverändert meldet, mit dem vorigen
Restore-Point. Unter den Optionen zeigt jeder Reader seinen Zustand: im Prüfmodus mit der Zahl der verglichenen
Backups, oder geprüft.

## Wenn ein Reader ausgeschaltet wird {#when-a-reader-is-switched-off}

Jede Abweichung, die diese Prüfungen finden, schaltet den Reader für das Array aus. Der Bereich des Arrays zeigt dann
den Grund, mit **Turn back on**, und der Alarm *BackdafuckupArrayReaderSwitchedOff* löst aus (siehe
[Monitoring mit Prometheus](monitoring.md)). Solange er aus ist, werden VMs auf den Volumes des Arrays wie gewohnt aus
ihren VM-Snapshots gelesen; keine Daten sind in Gefahr.

Melden Sie einen solchen Fall mit dem Session-Log. **Turn back on** schaltet den Reader wieder ein, sobald die Ursache
bekannt ist; die nächsten Backups laufen wieder im Prüfmodus.

## Objekte dieses Servers auf dem Array {#objects-of-this-server-on-the-array}

**Objects of this server on the array** listet die Snapshots und Bereitstellungen, die backdafuckup gerade auf dem
Array hat. Während Backups laufen, stehen dort die Snapshots und Bereitstellungen der laufenden Backups.

Jedes Objekt wird aufgezeichnet, bevor es angelegt wird. Nach einem Absturz entfernt das Aufräumen, was aufgezeichnet
wurde. Objekte dieses Servers, die kein Eintrag nennt, werden nach zwei Stunden entfernt. Der Snapshot-Ablauf entfernt
einen vergessenen Snapshot in jedem Fall.

## Ein Storage-System ändern oder entfernen {#change-or-remove-a-storage-system}

- **Test** meldet sich am Array an und liest seinen Zustand erneut. Dafür brauchen Sie die Rolle Operator.
- **Edit** (Stift) ändert den Namen, das Konto oder die Adresse. Ein leeres Passwort behält das gespeicherte. Das
  Speichern meldet sich zuerst mit den neuen Einstellungen an und ändert nichts, wenn das fehlschlägt. Eine neue Adresse
  braucht ein bestätigtes Zertifikat und muss zum selben Array führen (seine Seriennummer wird verglichen); ein anderes
  Array ist ein eigenes Storage-System. Eingeschaltete Volumes und Optionen bleiben.
- **Remove** (Papierkorb) lässt den Server das Array und seine Volumes vergessen. Das wird abgelehnt, solange
  Snapshots oder Bereitstellungen dieses Servers noch auf dem Array sind. Auf dem Array wird nichts geändert.
