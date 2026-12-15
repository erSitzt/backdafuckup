---
audience: [restore-operator]
group: restore
order: 30
translated-from: 2c7914979f16
---
# Instant Recovery

[Instant Recovery](glossary.md#instant-recovery) startet eine vSphere-, XCP-ng- oder Hyper-V-VM, oder einen physischen
Computer als VM, innerhalb von Minuten direkt aus ihrem Restore-Point, bevor etwas kopiert ist. Während sie läuft, verschieben Sie sie
auf den Produktionsspeicher (**Migrate**) oder stoppen sie, wenn Sie sie nicht mehr brauchen.

Sie brauchen:
- die Rolle Restore operator, global oder auf einer Objektgruppe, die die VM enthält. Mit der Rolle auf einer Gruppe
  läuft die VM nur in dem Pool oder vCenter, aus dem sie gesichert wurde. Ein Computer als VM braucht die globale Rolle.
- unter vSphere und XCP-ng den NFS-Server für Instant Recovery, von einem Administrator eingeschaltet (siehe
  [Vor der ersten Instant Recovery](#before-the-first-instant-recovery)). Hyper-V braucht ihn nicht.

## So funktioniert es {#how-it-works}

- Der Backup-Server stellt die Datenträger des Restore-Points per NFS 3 bereit: unter vSphere als Datastore, unter
  XCP-ng als Storage-Repository (SR). Sein Name beginnt mit `bdfu-ir-`. Ein Host Ihrer Wahl hängt ihn ein.
- Die VM wird um diese Datenträger herum angelegt, standardmäßig mit dem Namen `<name> (instant)`, neben dem Original,
  und eingeschaltet.
- Die VM liest ihre Datenträger aus dem Repository. Was sie schreibt, geht in ein Overlay auf dem Backup-Server; das
  Backup selbst wird nie verändert.
- Die Restore-Points, aus denen sie läuft, bleiben erhalten, bis die Instant Recovery endet.
- Eine VM läuft auf der Plattform, von der sie gesichert wurde. Ein Computer läuft auf jeder davon.
- Die VM startet mit den [UEFI-Variablen](glossary.md#uefi-variables) ihres Restore-Points, wenn er sie enthält, wie
  nach einem Restore. Ein vTPM behält seinen Inhalt nicht (siehe [Grenzen](#limits)). Ohne eigene UEFI-Variablen kann
  Secure Boot ausgeschaltet werden (siehe
  [Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)).

Unter Hyper-V gibt es kein NFS. Der [Host-Agent](hyper-v.md#host-agents) des gewählten Hosts liest die Datenträger des
Restore-Points über seine bestehende Verbindung vom Backup-Server und stellt sie seinem eigenen Host als iSCSI-Datenträger
auf 127.0.0.1 bereit. Die VM läuft von diesen Datenträgern als Pass-through-Datenträger. Was sie schreibt, geht in Overlays
in einem Ordner `bdfu-ir-…` auf einem Speicher Ihrer Wahl: einem Cluster Shared Volume oder einem Volume des Hosts.

Eine Instant Recovery ist für kurze Zeit gedacht: Migrieren oder stoppen Sie sie bald. Nach 24 Stunden (Voreinstellung)
warnt das Session-Log.

## Vor der ersten Instant Recovery {#before-the-first-instant-recovery}

Ein Administrator bereitet den Backup-Server einmal vor:

1. Schalten Sie in der Konfiguration des Servers den NFS-Server für Instant Recovery ein und starten Sie den Dienst neu
   (siehe [Konfigurationsreferenz](configuration.md)). Bis dahin sagt die Seite **Instant Recovery**, dass Instant
   Recovery auf diesem Backup-Server aus ist.
2. Lassen Sie die Hosts den Backup-Server über TCP/UDP 111 (Portmapper), TCP 2049 (NFS) und TCP/UDP 20048 (MOUNT)
   erreichen: von den VMkernel-Adressen der ESXi-Hosts und von den Schnittstellenadressen der XCP-ng-Hosts. Siehe
   [Voraussetzungen und Netzwerk-Ports](requirements.md).
3. Geben Sie unter vSphere dem vCenter-Konto die Berechtigungen für Instant Recovery (siehe
   [Konten und Berechtigungen](permissions.md)).
4. Planen Sie Platz für das Overlay auf dem Backup-Server ein: was die VMs schreiben, bis sie migriert oder gestoppt
   sind, plus ihre Auslagerungsdateien, wenn der ESXi-Host keinen eigenen Swap-Datastore hat.

Auf einem Linux-Backup-Server darf der NFS-Server des Kernels nicht laufen, da er Port 2049 belegt. Auf einem
Windows-Backup-Server darf die Windows-Rolle Server für NFS nicht installiert sein. Das Windows-Installationsskript
fügt die Firewall-Regeln hinzu, beschränkt auf die Adressen der Hosts:

```powershell
.\install-service.ps1 -InstantRecoveryFirewall -NfsClients 192.0.2.11,192.0.2.12
```

### Hyper-V-Hosts {#hyper-v-hosts}

Die Schritte 1 bis 4 gelten nur für vSphere und XCP-ng. Ein Hyper-V-Host braucht:
- seinen [Host-Agent](hyper-v.md#host-agents), verbunden. Er öffnet keinen neuen Port: Die Datenträger kommen über seine
  Verbindung zum Backup-Server.
- den Dienst Microsoft iSCSI Initiator, nicht deaktiviert. Der Agent startet ihn, wenn er angehalten ist.
- die SAN-Richtlinie, die neue gemeinsam genutzte Datenträger offline hält, wie Windows Server sie standardmäßig hat
  (`Get-StorageSetting` zeigt `OfflineShared` oder `OfflineAll`). Mit einer anderen Richtlinie lehnt der Agent ab, da
  Windows die Datenträger sonst auf dem Host online schalten würde. Die Meldung nennt den Befehl, der die Richtlinie setzt.
- Platz auf dem gewählten Speicher für das, was die VMs schreiben, bis sie migriert oder gestoppt sind.

## Eine Instant Recovery starten {#start-an-instant-recovery}

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) und wählen Sie **Restore**.
2. Wählen Sie **Entire VM** für eine VM oder **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)** für einen
   Computer.
3. Wählen Sie für eine VM im Schritt **Mode** des Assistenten den Link **Instant recovery** (im Hinweis "Needed right
   now?"). Die Seite **Instant Recovery** öffnet sich mit einem Formular, um die VM jetzt zu starten.
4. Wählen Sie den **vCenter, XCP-ng pool or Hyper-V host**.
5. Wählen Sie den **ESXi host**, den **XCP-ng host** oder den **Hyper-V host**, der die VM ausführt.
6. Lesen Sie unter vSphere und XCP-ng die Prüfung unter dem Host. Sie nennt die Adressen des Hosts, die Ports, die die
   Firewall des Backup-Servers hereinlassen muss, und jedes Problem mit dem Host. Ein Host, der getrennt ist, im
   Wartungsmodus steht oder seine Grenze an NFS-Datastores erreicht hat, lässt sich nicht nutzen. Wählen Sie unter
   Hyper-V stattdessen den **Storage for what the VM writes**: ein Cluster Shared Volume oder ein Volume des Hosts.
   Vorgewählt ist ein Cluster Shared Volume, wenn es eines gibt, sonst das Volume des Hosts mit dem meisten freien
   Platz.
7. Prüfen Sie den **VM name**.
8. Wählen Sie unter vSphere optional einen **VM folder** (leer: der VM-Ordner des Datacenters) und einen
   **Resource pool** (leer: der Cluster des Hosts).
9. Wählen Sie ein Netzwerk für jede NIC.
10. Lassen Sie **Connect the NICs at power-on** ausgeschaltet, solange die ursprüngliche VM noch mit denselben Adressen
    laufen könnte.
11. Fehlen dem Restore-Point Datenträger der VM (siehe
    [Datenträger, die nicht im Restore-Point sind](restore-vm.md#disks-not-in-the-restore-point)), starten sie leer.
    **Leave out disks that are not in the backup** startet die VM ohne sie.
12. Geben Sie unter vSphere und XCP-ng optional ein **Limit for what the VM writes (GiB)** ein. Leer: der freie Platz
    des Overlay-Volumes. Unter Hyper-V ist der freie Platz des gewählten Speichers die Grenze.
13. Wählen Sie **Start instant recovery**.

Die Session-Seite öffnet sich. Die VM steht unter **Restore → Instant Recovery**, solange sie läuft.

Die VM bekommt neue MAC-Adressen. Ohne **Connect the NICs at power-on** starten ihre NICs unter vSphere getrennt
(verbinden Sie sie später in vCenter); unter XCP-ng lassen sie keinen Verkehr durch, bis Sie sie in Xen Orchestra
einschalten; unter Hyper-V starten sie ohne virtuellen Switch (verbinden Sie sie später im Hyper-V-Manager).

> [!IMPORTANT]
> Ein ESXi-Host ohne eigenen Swap-Datastore legt die Auslagerungsdatei der VM, so groß wie ihr Arbeitsspeicher, in den
> Datastore der Instant Recovery. Das Schreiblimit muss dann mindestens der Arbeitsspeicher der VM plus 1 GiB sein; das
> Formular nennt Ihnen das Minimum.

Ein Computer läuft als VM, die aus seinen Eckdaten gebaut wird: seinen CPUs, seinem Arbeitsspeicher und seiner
Firmware. Unter vSphere bekommt er einen LSI-Logic-SAS-Controller und einen E1000E-Netzwerkadapter; unter XCP-ng
entsteht er aus der Vorlage des Pools für sein Windows; unter Hyper-V bekommt er den synthetischen SCSI-Controller und
Netzwerkadapter. Windows wird im Overlay angepasst, um dort zu booten; das Backup
wird nicht verändert.

## Eine laufende Instant Recovery verfolgen {#watch-a-running-instant-recovery}

**Restore → Instant Recovery** listet die laufenden Instant Recoveries:
- **Runs on**: der Pool oder das vCenter und der Host.
- **Datastore**: der Datastore oder das SR und sein Export auf dem Backup-Server; unter Hyper-V der Ordner der Instant
  Recovery auf dem Host.
- **Age**: wie lange sie schon läuft.
- **Written**: was die VM in das Overlay geschrieben hat, und das Limit mit einem Balken (unter Hyper-V gibt es kein
  Limit).
- **State** und der Knopf **Session log**.

Beendete stehen unter **Finished**.

## Auf den Produktionsspeicher migrieren {#migrate-to-production-storage}

Das Migrieren verschiebt die Datenträger der VM im laufenden Betrieb auf den Produktionsspeicher. Danach ist sie eine
gewöhnliche VM.

1. Öffnen Sie **Restore → Instant Recovery**.
2. Wählen Sie **Migrate** in der Zeile der Instant Recovery.
3. Wählen Sie den **Datastore** (vSphere), das **SR** (XCP-ng) oder den **Storage** (Hyper-V: ein Cluster Shared
   Volume oder ein Volume des Hosts, auf dem die VM läuft).
4. Wählen Sie unter vSphere optional einen anderen **Host**.
5. Wählen Sie unter vSphere **Thin disks** oder **Thick disks (lazy zeroed)**.
6. Wählen Sie **Migrate**.

Das Session-Log zeigt den Fortschritt. Wenn die Datenträger verschoben sind, wird der Datastore oder das SR der Instant
Recovery entfernt und das Overlay gelöscht. Nehmen Sie die VM in einen Backup-Job auf (siehe
[Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job)).

- Unter vSphere kopiert Storage vMotion die Datenträger und Dateien.
- Unter XCP-ng werden die Datenträger nacheinander verschoben. Das SR muss an den Host angebunden sein, auf dem die VM
  läuft (ein gemeinsames SR oder eines dieses Hosts), und die VM muss laufen.
- Unter Hyper-V kopiert der Host-Agent die Datenträger im laufenden Betrieb in dynamische VHDX-Dateien in einem Ordner
  mit dem Namen der VM auf dem Speicher. Dann wird die VM über ihre Integrationsdienste sauber heruntergefahren, bekommt
  die Dateien anstelle ihrer Pass-through-Datenträger und startet wieder: Sie ist etwa eine Minute aus. Ihre
  Konfiguration zieht aus dem Ordner der Instant Recovery in denselben Ordner; gelingt das nicht, warnt das Log und
  nennt, wo sie geblieben ist. Auf einem Cluster Shared Volume wird die VM eine Rolle des Clusters. Eine VM, die
  gespeichert oder angehalten ist oder nicht sauber herunterfährt, wird nicht umgestellt und läuft weiter wie bisher.
- Eine fehlgeschlagene Migration lässt die VM vom Backup-Server aus weiterlaufen und sagt, warum.

## Eine Instant Recovery stoppen {#stop-an-instant-recovery}

> [!WARNING]
> Das Stoppen entfernt die VM. Was sie seit ihrem Start geschrieben hat, geht verloren. Migrieren Sie sie stattdessen,
> um sie zu behalten.

1. Öffnen Sie **Restore → Instant Recovery**.
2. Wählen Sie **Stop** in der Zeile der Instant Recovery.
3. Geben Sie zur Bestätigung den Namen der VM ein.
4. Wählen Sie **Stop**.

Die VM wird ausgeschaltet und entfernt, und der Datastore oder das SR wird entfernt; das Overlay wird gelöscht. Unter
Hyper-V beendet der Host-Agent die iSCSI-Datenträger und löscht die Overlays mit dem Ordner `bdfu-ir-…`. Auf
anderem Speicher wird nichts gelöscht: Unter vSphere wird die VM nur abgemeldet. Eine VM, die einen Datenträger auf
einem anderen Datastore oder SR hat (von Hand hinzugefügt), wird nicht gestoppt; migrieren Sie sie stattdessen. Die
Session unter **History** zu stoppen ist dasselbe wie **Stop**.

Wenn Sie die VM in vCenter von Hand migrieren oder löschen, bemerkt die Instant Recovery das innerhalb von Sekunden und
endet, sobald keine VM mehr auf ihrem Datastore liegt.

## Während sie läuft {#while-it-runs}

- Der Backup-Dienst startet neu: Die Datenträgerzugriffe der VM warten, bis der Dienst zurück ist, und gehen dann weiter.
  Gäste vertragen Pausen bis zu ihrem Datenträger-Timeout. Aktualisieren Sie den Backup-Server erst nach dem Migrieren.
- Der Host-Agent startet neu (Hyper-V): Er stellt die Datenträger mit dem, was die VM geschrieben hat, wieder bereit und
  verbindet sie mit dem Backup-Server, sobald dieser erreichbar ist. Solange warten die Datenträgerzugriffe der VM, wie
  bei einem Neustart des Backup-Dienstes. Der Agent aktualisiert sich nicht, solange auf seinem Host eine Instant
  Recovery läuft.
- Das Schreiblimit ist erreicht (vSphere): ESXi pausiert die VM mit der Frage "There is no more space for virtual
  disk …". Die VM kann mit dieser Instant Recovery nicht weiterlaufen. Stoppen Sie sie (was sie geschrieben hat, geht
  verloren) und starten Sie neu mit einem höheren Limit oder ohne Limit.
- Sie läuft lange: Nach 24 Stunden (Voreinstellung) warnt das Session-Log, und das Monitoring löst einen Alarm aus
  (siehe [Monitoring mit Prometheus](monitoring.md)).

## Grenzen {#limits}

- vSphere: ein Host pro Instant Recovery (**Migrate** kann den Host wechseln). Verschlüsselte Datenträger werden
  abgelehnt. Ein virtuelles TPM wird nicht übernommen: Windows auf einem Volume, das BitLocker mit dem TPM schützt,
  startet nicht ohne seinen Wiederherstellungsschlüssel. Eine vollständige Wiederherstellung behält den vTPM (siehe
  [Secure Boot, UEFI-Variablen und vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)). Das VM-Verzeichnis ist
  nicht verschlüsselt, daher werden die
  gesicherten UEFI-Variablen eines verschlüsselten VM-Verzeichnisses nicht verwendet: Die VM startet mit den
  ESXi-Standardwerten. Datenträger, die im Backup ausgelassen wurden, starten leer; physische Raw Device Mappings sind
  nicht in Backups enthalten.
- XCP-ng: ein Host pro Instant Recovery; Datenträger bis 2040 GiB. Der Inhalt eines vTPM ist nicht im Backup.
- Hyper-V: ein Host pro Instant Recovery. Die VM läuft von Pass-through-Datenträgern: Sie nimmt keine Checkpoints, wird
  also nicht gesichert, und lässt sich nicht auf einen anderen Knoten des Clusters verschieben, bis sie migriert ist.
  Starten Sie den Host nicht neu, solange auf ihm eine Instant Recovery läuft: Windows kann die Datenträger danach anders
  nummerieren. Ein vTPM kommt neu und leer: BitLocker mit einer TPM-Schutzvorrichtung fragt nach seinem
  Wiederherstellungsschlüssel.
- Wie viele Instant Recoveries gleichzeitig laufen und wie viele VMs eine haben darf, wird in der Konfiguration
  eingestellt (siehe [Konfigurationsreferenz](configuration.md)).

## Wenn der Host nicht einhängen kann {#when-the-host-cannot-mount}

Die Session schlägt fehl und nennt den Host, die Adresse und den Export des Backup-Servers und was der NFS-Server von
jeder Adresse des Hosts gesehen hat, zum Beispiel: "192.0.2.21 has not reached this server on any of 111/tcp
(portmapper), 20048/tcp (MOUNT), 2049/tcp (NFS)". Alles, was der Start angelegt hat, wird wieder entfernt.

Prüfen Sie die Firewall zwischen dem Host und dem Backup-Server. Erreicht der Host den Backup-Server über eine andere
seiner Adressen, über NAT oder per Name, stellt ein Administrator in der Konfiguration die Adresse ein, von der der
Host einhängt (siehe [Konfigurationsreferenz](configuration.md)).
