---
audience: [administrator]
group: back-up
order: 10
translated-from: 7abb3c80a838
---
# XCP-ng- und XenServer-Pools

Verbinden Sie einen XCP-ng- oder XenServer-Pool, damit backdafuckup seine VMs sichern und VMs dort wiederherstellen
kann. Zum Hinzufügen und Entfernen eines Pools brauchen Sie die Rolle Administrator; ein Operator kann ihn neu scannen.

Der Pool braucht:
- XCP-ng 8.3 oder XenServer 8.
- Ein Konto für die Verbindung: `root` oder einen anderen Pool-Administrator. Mit rollenbasierter Zugriffskontrolle im
  Pool funktioniert ein Konto mit der Rolle Pool Admin oder Pool Operator. Ein Konto mit reinem Lesezugriff reicht
  nicht: Backups legen Snapshots an, schalten die Änderungsverfolgung ein und lesen die Datenträger. Siehe
  [Konten und Berechtigungen](permissions.md).
- Ein Pool-Netzwerk mit dem Zweck NBD, das der Backup-Server erreicht, siehe
  [NBD in einem Pool-Netzwerk einschalten](#enable-nbd-on-a-pool-network). Ohne dieses Netzwerk weichen Backups auf den
  langsameren HTTP-Export aus.
- Einen Netzwerkweg vom Backup-Server zu jedem Host: TCP 443 und TCP 10809 im NBD-Netzwerk. Der Backup-Server braucht
  außerdem DNS für die Namen der Hosts. Alle Ports stehen in [Voraussetzungen und Netzwerk-Ports](requirements.md).

## Einen XCP-ng-Pool hinzufügen {#add-an-xcp-ng-pool}

1. Öffnen Sie **Sources → Virtualization** und wählen Sie **Add pool, vCenter or Hyper-V**.
2. Lassen Sie **XCP-ng / XenServer pool** gewählt.
3. Geben Sie unter **Host name or IP address** einen beliebigen Host des Pools ein, zum Beispiel
   `xcp-host-1.example.com`. Lassen Sie **Port** auf 443.
4. Wählen Sie **Next**. backdafuckup verbindet sich und zeigt das Zertifikat des Hosts.
5. Vergleichen Sie **Public key SHA-256** mit dem Wert auf dem Host. Führen Sie auf der Konsole des Hosts aus:

   ```bash
   openssl x509 -in /etc/xensource/xapi-ssl.pem -noout -pubkey | openssl pkey -pubin -outform der | sha256sum
   ```

6. Wenn beide übereinstimmen, wählen Sie **Trust certificate**.
7. Prüfen Sie den **Display name**. Unter diesem Namen erscheint der Pool in Listen, Jobs und Sessions; vorgeschlagen
   wird die Adresse.
8. Geben Sie **User name** und **Password** ein. Der Benutzername ist `root`, sofern Sie ihn nicht ändern.
9. Lassen Sie **Allow unencrypted NBD on networks with the purpose insecure_nbd** ausgeschaltet, es sei denn, der Pool
   ist ein isoliertes Testlabor, dessen NBD-Netzwerk keine Verschlüsselung hat.
10. Wählen Sie **Connect and add**.

Ist die eingegebene Adresse ein Pool-Mitglied und nicht der Pool-Master, zeigt backdafuckup als Nächstes das Zertifikat
des Masters. Prüfen Sie es auf dieselbe Weise und wählen Sie **Trust certificate**; dann ist der Pool hinzugefügt. Die
Zertifikate der anderen Hosts kommen vom Master, Sie bestätigen also nur eines oder zwei.

Der Pool erscheint unter **Sources → Virtualization** mit seinem Produkt, seiner Version und seinem Master. Klappen Sie
ihn auf, um die vertrauenswürdigen Zertifikate seiner Hosts zu sehen. Schlägt die Verbindung später fehl, zeigt der Pool
einen Fehler mit dem Grund.

> [!NOTE]
> Der Anzeigename muss eindeutig sein, und jeder Pool lässt sich nur einmal hinzufügen. Ein zweiter Versuch mit einem
> anderen Host desselben Pools meldet, dass der Pool schon registriert ist.

## Einen Pool neu scannen {#rescan-a-pool}

Sie brauchen die Rolle Operator.

backdafuckup liest die VMs, Hosts, Speicher und Netzwerke des Pools, wenn Sie ihn hinzufügen. Nachdem Sie VMs angelegt
oder den Pool geändert haben, klappen Sie den Pool unter **Sources → Virtualization** auf und wählen Sie **Rescan**. Der
Job-Editor und **Sources → Inventory** zeigen dann den aktuellen Stand.

## Das Konto ändern {#change-the-account}

Wenn sich das Passwort des Pool-Benutzers ändert oder der Pool einen anderen Benutzer verwenden soll:

1. Öffnen Sie **Sources → Virtualization** und klappen Sie den Pool auf.
2. Wählen Sie **Change account**, geben Sie **User** und **Password** ein und wählen Sie **Sign in and save**.

Der Server meldet sich zuerst mit dem neuen Konto an. Er behält das Konto nur, wenn er damit denselben Pool erreicht;
sonst nennt er den Pool, den das Konto erreicht. Jobs, Restore-Points und die vertrauenswürdigen Host-Zertifikate
bleiben.

## Einen Pool entfernen {#remove-a-pool}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Sources → Virtualization** und klappen Sie den Pool auf.
2. Wählen Sie **Remove** und bestätigen Sie mit **Remove**.

Die Restore-Points seiner VMs bleiben für Restores verfügbar. Einen Pool, den Backup-Jobs noch verwenden, können Sie
nicht entfernen: [Löschen Sie zuerst diese Jobs](backup-jobs.md#delete-a-job).

## NBD in einem Pool-Netzwerk einschalten {#enable-nbd-on-a-pool-network}

Backups lesen VM-Datenträger am schnellsten über [NBD](glossary.md#nbd): mehrere Verbindungen pro Datenträger, mit TLS
verschlüsselt, und bei inkrementellen Backups nur die geänderten Blöcke. Geben Sie einem Pool-Netzwerk den Zweck NBD.
Führen Sie dies auf einem Host des Pools als `root` aus:

```bash
xe network-list                                    # find the network's UUID
xe network-param-add param-name=purpose param-key=nbd uuid=<network-uuid>
```

Der Backup-Server muss die Adressen der Hosts in diesem Netzwerk auf TCP 10809 erreichen. **Sources → Inventory** zeigt
das Ergebnis: Auf dem Reiter **Networks** des Pools zeigt die Spalte **NBD** `tls` für ein Netzwerk mit dem Zweck NBD.

Der Zweck `insecure_nbd` (NBD ohne TLS) ist nur für isolierte Testlabore gedacht. Haken Sie für einen solchen Pool beim
Hinzufügen **Allow unencrypted NBD on networks with the purpose insecure_nbd** an; **Sources → Inventory** zeigt das
Netzwerk als `insecure`.

### Wenn NBD-Verbindungen fehlschlagen {#if-nbd-connections-fail}

Wenn NBD-Verbindungen in ein Timeout laufen ("no answer to the TCP connection"), werden die Pakete unterwegs verworfen
oder die Antworten der Hosts kommen nie zurück. Prüfen Sie zwei Dinge:
- Die Firewall: Eine Firewall zwischen Backup-Server und Hosts oder die eigene Firewall der Hosts kann TCP 10809
  blockieren.
- Den Rückweg: Die Schnittstellen der Hosts im NBD-Netzwerk brauchen eine Route zurück zum Backup-Server. Entweder hat
  dieses Netzwerk ein Gateway, oder der Backup-Server hat eine Adresse im selben Subnetz. Ein NBD-Netzwerk ohne Gateway,
  mit dem der Backup-Server nicht direkt verbunden ist, nimmt keine Verbindungen von außen an.

Wenn NBD-Verbindungen mit "Connection refused" fehlschlagen, führen Sie diese Befehle auf einem Host aus. Sie zeigen,
welches Netzwerk den Zweck NBD hat, welche Adresse jeder Host darin hat und ob der NBD-Dienst lauscht:

```bash
xe network-list params=uuid,name-label,purpose
xe pif-list params=host-name-label,network-name-label,IP
systemctl status xapi-nbd
ss -ltnp | grep 10809
```

Das Session-Log eines Backups nennt jeden NBD-Verbindungsversuch mit Adresse, Port, Host, Netzwerk, Dauer und Fehler und
sagt, warum ein Backup stattdessen den HTTP-Export verwendet hat.

## Datenträger-Transport {#disk-transport}

Jeder Backup-Job wählt, wie er die Datenträger liest: **Disk transport** im Abschnitt **Transport and performance** des
Jobs (siehe [Transport und Leistung](backup-jobs.md#transport-and-performance)).

| Einstellung | Was sie bewirkt |
|---|---|
| **Automatic (NBD, otherwise HTTP export)** | NBD, wenn der Pool ein erreichbares NBD-Netzwerk bietet, sonst der HTTP-Export, mit einer Warnung im Session-Log. Die Voreinstellung. |
| **NBD only** | Die VM schlägt fehl, wenn NBD nicht verwendet werden kann. |
| **HTTP export only** | Immer der HTTP-Export. |

Der HTTP-Export braucht keine Netzwerkeinrichtung: Er liest über den HTTPS-Port 443 der Hosts. Er verwendet aber einen
Stream pro Datenträger und überträgt bei jedem Backup den ganzen belegten Datenträger, auch bei inkrementellen. Das
Repository speichert trotzdem nur neue Daten.

XCP-ng nimmt höchstens 16 NBD-Verbindungen gleichzeitig an. Halten Sie **VMs in parallel** × **Disks per VM in parallel**
× **NBD connections per disk** der Jobs, die zusammen laufen, bei 16 oder darunter.

## VM-Snapshots {#vm-snapshots}

backdafuckup sichert eine VM aus einem Snapshot, den es löscht, wenn die Datenträger gelesen sind. Einige Dinge im Pool
entscheiden, wie lange ein Snapshot dauert und ob er sich überhaupt machen lässt.

### Ein Snapshot pro Speicher gleichzeitig {#one-snapshot-per-storage-at-a-time}

Von VMs auf demselben Storage-Repository werden die Snapshots nacheinander gemacht; auf gemeinsamem LVM-Speicher
verarbeitet XCP-ng Snapshots ohnehin einzeln. Die Wartezeit liegt vor dem Einfrieren des Gasts und erscheint im
Session-Log ("Waited 12.3 s for the snapshot of another VM on 'storage'"). Das Lesen der Datenträger läuft weiterhin
parallel. Sie können das in der [Konfigurationsreferenz](configuration.md) ausschalten.

### Datenträger von Backups auslassen {#leave-disks-out-of-backups}

Ein Datenträger mit `[NOBAK]` im Namen kommt nicht in den Snapshot und wird nicht gesichert. Verwenden Sie das für
Scratch-Datenträger oder das cloud-init-Konfigurationslaufwerk. Xen Orchestra verwendet dieselbe Markierung.

Ein Restore der VM legt einen solchen Datenträger wieder an, leer und gleich groß: auf dem Speicher, den Sie dafür
wählen, sonst an seinem ursprünglichen Ort, sonst neben dem ersten wiederhergestellten Datenträger. Ein Snapshot mit
Arbeitsspeicher nimmt einen solchen Datenträger mit, ebenso ein Pool, dessen XAPI keine Datenträger aus einem Snapshot
auslassen kann: Der Datenträger wird nicht gelesen, und sein Snapshot wird gelöscht.

Sie können Datenträger auch in einem Job für eine VM auslassen, ohne sie umzubenennen: siehe
[Einstellungen je VM](backup-jobs.md#settings-per-vm).

### Freier Platz auf dem Speicher {#free-space-on-the-storage}

Vor dem Snapshot muss jeder Speicher der VM mindestens 5 % freien Platz haben. Ein Snapshot belegt Platz, bis er
gelöscht wird, und ein voller Speicher hält die laufenden VMs darauf an. Hat ein Speicher weniger, schlägt die VM fehl,
mit dem Namen des Speichers, seinem freien Platz und der Grenze; es wird kein Snapshot gemacht und der Gast wird nicht
eingefroren. Das Session-Log zeigt den freien Platz bei jedem Snapshot. Die Grenze wird in der
[Konfigurationsreferenz](configuration.md) eingestellt.

### Snapshots mit Arbeitsspeicher {#snapshots-with-memory}

Der Schalter **With memory** in der VM-Liste eines Jobs macht einen Snapshot mit dem RAM der VM. XCP-ng pausiert die VM,
schreibt ihren RAM in ein Speicherabbild, erfasst alle ihre Datenträger und setzt sie fort. Was Sie bekommen:
- Die Datenträger passen zueinander, und der Restore-Point enthält den RAM (Chip **RAM**).
- Ein Restore kann die VM dort fortsetzen, wo sie war, oder sie wie nach einem Stromausfall der ganzen VM starten.

Was es kostet:
- Die VM pausiert, während ihr RAM geschrieben und jeder Datenträger erfasst wird. Das Session-Log nennt die Pause.
- Während des Backups belegt das Speicherabbild Platz in RAM-Größe auf dem Suspend-Speicher (geprüft wie der freie Platz
  oben).
- Jeder Restore-Point enthält das komprimierte RAM-Abbild, das jedes Mal vollständig gelesen wird.

Das Speicherabbild geht auf den Suspend-Speicher der VM, sonst auf den des Pools, sonst auf den des Hosts, auf dem die VM
läuft; das ist oft seine langsame lokale Festplatte. Geben Sie der VM oder dem Pool einen schnellen gemeinsamen Speicher
als Suspend-Speicher:

```bash
xe vm-param-set uuid=<vm-uuid> suspend-SR-uuid=<sr-uuid>
xe pool-param-set uuid=<pool-uuid> suspend-image-SR=<sr-uuid>
```

Das Session-Log sagt, wenn das Abbild auf einen lokalen Speicher geht.

> [!WARNING]
> Die Uhr des Gasts steht während der Pause still, und Windows stellt sie danach nicht immer neu. Ein Domänenmitglied,
> das mehr als 5 Minuten abweicht, kann sich nicht mehr an der Domäne anmelden. Geben Sie solchen VMs eine
> funktionierende Zeitquelle (die Domänenhierarchie oder NTP) und halten Sie die Pause kurz.

Grenzen:
- Mit `[NOBAK]` markierte Datenträger werden ebenfalls erfasst. Sie werden nicht gesichert, und ihre Snapshots werden
  gelöscht.
- Diese VMs bekommen keine Gastverarbeitung, ihre Restore-Points haben also keine Angaben zu SQL Server oder Active
  Directory.
- Eine VM, die nicht läuft, bekommt einen normalen Snapshot.

### VMs mit mehreren Datenträgern {#vms-with-several-disks}

XCP-ng erfasst die Datenträger einer VM nacheinander, jeden einzeln pausiert, sie werden also mit Sekunden Abstand
erfasst. Sofern der Gast seine Schreibzugriffe nicht während des ganzen Snapshots angehalten hat
([anwendungskonsistent](glossary.md#application-consistent)), ist ein solcher Restore-Point über seine Datenträger
hinweg nicht konsistent. Daten, die sich über mehrere Datenträger erstrecken, passen nach einem Restore womöglich nicht
zusammen, zum Beispiel eine Datenbank und ihr Log auf zwei Datenträgern oder ein Volume über mehrere Datenträger.

Der Restore-Point sagt dann "The N disks were captured one after another over X s" und gilt mit einer Warnung als
absturzkonsistent; das Ergebnis der Session ändert sich nicht. Schalten Sie für solche VMs die Gastverarbeitung ein
(siehe [Gast-Agenten](guest-agents.md)) oder verwenden Sie einen Snapshot mit Arbeitsspeicher.

## Änderungsverfolgung (CBT) {#changed-block-tracking-cbt}

backdafuckup schaltet [CBT](glossary.md#cbt) auf jedem Datenträger ein, den es sichert. Damit lesen inkrementelle Backups
über NBD nur die geänderten Blöcke. Inkrementelle Backups brauchen keine Einstellung.

- Solange CBT an ist, lässt sich ein Datenträger nicht auf anderen Speicher verschieben, während seine VM läuft
  (Storage-Live-Migration).
- Nach einem Absturz eines Hosts kann die Änderungsverfolgung eines Datenträgers zurückgesetzt werden. Das nächste Backup
  liest diesen Datenträger dann vollständig.
- Auch eine Migration einer VM kann ihre Änderungsverfolgung zurücksetzen, auch innerhalb des Pools und auf demselben
  Speicher, zum Beispiel wenn ein Rolling Pool Update die Hosts räumt. Das nächste Backup liest die Datenträger der VM
  vollständig, mit einer Warnung. Die Backups danach sind wieder inkrementell.
- Ein anderes Backup-Produkt, das CBT auf denselben Datenträgern verwendet, unterbricht die Kette nicht: Jedes Produkt
  führt seine eigene Änderungsverfolgung.

> [!TIP]
> Planen Sie nach jedem Host-Update ein vollständiges Lesen der migrierten VMs ein. Mit NBD dauert dieser Lauf so lange
> wie ein Vollbackup. Mit dem HTTP-Export bleibt die Zeit gleich, da jedes Backup ohnehin den ganzen belegten
> Datenträger liest.

Wenn die Kette einer VM bricht, sagt das Session-Log warum. Für jeden Datenträger zeigt es die Antwort von XCP-ng und den
Zustand der Tracking-Daten. Einmal pro VM listet es, was XCP-ng seit dem vorigen Backup aufgezeichnet hat: die
Migrationen der VM (von welchem Host zu welchem und wann) und die Neustarts der Hosts. Zum Beispiel:

```
Changed block tracking of app01: since the previous backup's snapshot (2026-11-06 15:01 UTC) XAPI recorded:
host xcp-host-1 was restarted at 2026-11-07 08:50 UTC; app01 was migrated from host xcp-host-2 to host xcp-host-1 at 2026-11-07 08:55 UTC; …
```

Hat XCP-ng keines von beidem aufgezeichnet, sagt die Zeile das und nennt die anderen Ursachen: Der Datenträger wurde auf
einen anderen Speicher verschoben, oder CBT wurde aus- und wieder eingeschaltet. XCP-ng behält nur eine begrenzte Zahl
von Meldungen, auf einem stark genutzten Pool können ältere Migrationen also fehlen.

## Restores in den Pool {#restores-into-the-pool}

Ein Restore schreibt jeden Datenträger über HTTPS (Port 443) zum Pool-Master oder, bei lokalem Speicher, zu dem Host,
der den Speicher hat. Nur die Teile eines Datenträgers, die Daten enthalten, werden gesendet; leere Bereiche werden
weder gesendet noch geschrieben. Das Session-Log nennt den Ziel-Host und wie viel gesendet wird. Lehnt ein Host den
Upload ab, hat die [Konfigurationsreferenz](configuration.md) eine Einstellung, die stattdessen jedes Byte des
Datenträgers sendet.

Die [UEFI-Variablen](glossary.md#uefi-variables) einer VM sind in jedem Restore-Point Teil ihrer Konfiguration, und ein
Restore oder eine Instant Recovery bringt sie zurück. Der Inhalt eines vTPM wird nicht gesichert. Eine VM ohne eigene
UEFI-Variablen, etwa ein als VM wiederhergestellter Computer, startet mit den UEFI-Zertifikaten des Pools; fehlt in
deren db das Zertifikat, das ihr Bootmanager braucht, wird Secure Boot mit einer Warnung ausgeschaltet (siehe
[Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)).

Wie Sie eine VM wiederherstellen: [Eine ganze VM wiederherstellen](restore-vm.md) und
[Instant Recovery](instant-recovery.md).
