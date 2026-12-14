---
audience: [restore-operator]
group: restore
order: 20
translated-from: dc9c4b452422
---
# Eine ganze VM wiederherstellen

Dieses Kapitel ist für Benutzer mit der Rolle Restore operator, die eine ganze VM zurückholen: über das Original oder
als neue VM daneben. Es behandelt auch physische Computer, die als VMs wiederhergestellt werden, und VMs, die direkt von
Tape wiederhergestellt werden.

Sie brauchen:
- die Rolle Restore operator, global oder auf einer Objektgruppe, die die VM enthält;
- den XCP-ng-Pool, das vCenter oder den Hyper-V-Host oder -Cluster, aus dem die VM gesichert wurde, verbunden unter
  **Sources → Virtualization**. Ist er nicht mehr verbunden, lässt sich die VM nur als neue VM in einen anderen derselben
  Art wiederherstellen.

Eine VM kehrt auf die Art von Plattform zurück, von der sie gesichert wurde: eine XCP-ng-VM in einen XCP-ng-Pool, eine
vSphere-VM in ein vCenter, eine Hyper-V-VM in einen Hyper-V-Host oder -Cluster. Mit einer Rolle auf einer Objektgruppe
geht sie nur in den Pool, das vCenter oder die Hyper-V-Verbindung, aus dem sie gesichert wurde.

> [!TIP]
> Die VM soll in wenigen Minuten laufen? [Instant Recovery](instant-recovery.md) startet sie direkt aus dem Backup und
> verschiebt sie später im laufenden Betrieb auf den Produktionsspeicher.

## An einem neuen Ort wiederherstellen {#restore-to-a-new-location}

Neben dem Original wird eine neue VM angelegt; das Original bleibt unberührt. Nutzen Sie das, um eine Kopie zu bekommen,
um in einen anderen Pool oder ein anderes vCenter wiederherzustellen oder um Speicher und Netzwerke zu ändern.

![Der Restore-Assistent im Schritt Target: Pool, Name der neuen VM, Host und Speicher je Datenträger](images/restore-wizard.png)

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) und wählen Sie **Restore**.
2. Wählen Sie **Entire VM**. Der Assistent **Restore Entire VM** öffnet sich.
3. Wählen Sie im Schritt **Mode** **Restore to a new location or with different settings**.
4. Wählen Sie **Next**.
5. Wählen Sie den **Target pool** (für eine vSphere-VM das **Target vCenter**, für eine Hyper-V-VM den **Target Hyper-V
   host or cluster**).
6. Prüfen Sie den **VM name**. Es ist der ursprüngliche Name mit angehängtem `_restored`.
7. Wählen Sie optional einen **Host**, auf dem die VM laufen soll. Unter Hyper-V heißt leer: der Host, auf dem die VM
   lief, oder der Host des unten gewählten Volumes.
8. Wählen Sie für eine vSphere-VM den **VM folder** und den **Resource pool**. Es sind die der ursprünglichen VM, wenn
   sie in diesem vCenter ist.
9. Wählen Sie unter **Storage per disk** (vSphere: **Datastore per disk (new disks are thin)**; Hyper-V: **Volume per
   disk (new disks are dynamic VHDX files)**), wohin jeder Datenträger kommt. Unter Hyper-V ist das ein Cluster Shared
   Volume oder ein Volume des Hosts.
10. Wählen Sie **Next**.
11. Wählen Sie im Schritt **Network** ein Netzwerk für jede NIC (unter Hyper-V einen virtuellen Switch). Eine NIC behält
    ihr Netzwerk, wenn das Ziel eines mit demselben Namen hat.
12. Lassen Sie **Generate new MAC addresses** eingeschaltet, solange das Original existiert.
13. Wählen Sie für eine vSphere- oder Hyper-V-VM die **Network connection at the first start**: **Automatic** lässt die
    NICs getrennt, solange die ursprüngliche VM existiert (unter Hyper-V sind sie dann mit keinem Switch verbunden).
14. Haken Sie optional **Power on the VM after the restore** an.
15. Wählen Sie **Next** und prüfen Sie die **Summary**.
16. Wählen Sie **Restore**.

Die Session-Seite öffnet sich und zeigt den Fortschritt. Fehlt einem Schritt etwas, sagt eine Warnung darunter, was, und
**Next** bleibt gesperrt, bis Sie es beheben.

> [!WARNING]
> Eine Kopie startet mit den Einstellungen des Originals im Gast: seinem Hostnamen und seinen IP-Adressen. Halten Sie sie
> vom Netzwerk fern oder in einem isolierten Netzwerk, solange das Original läuft.

Unter vSphere bekommt die neue VM eine neue BIOS-UUID. Ihre Datenträger werden als neue Thin-Datenträger in einem Ordner
mit dem Namen der VM angelegt.

Unter Hyper-V bekommt die neue VM eine neue BIOS-GUID. Ihre Datenträger werden dynamische VHDX-Dateien in einem Ordner
mit dem Namen der VM, die nur die Daten enthalten. Eine VM, deren Datenträger alle auf Cluster Shared Volumes liegen,
wird eine hochverfügbare Rolle des Clusters; das Session-Log zeigt, was der Cluster zur neuen Rolle meldet.

## Am ursprünglichen Ort wiederherstellen {#restore-to-the-original-location}

Die VM kommt dorthin zurück, wo sie gesichert wurde, mit ihrem Namen, ihrem Speicher, ihren Netzwerken und ihren
MAC-Adressen, sodass der Gast seine Netzwerkeinstellungen behält (statische Adressen, DHCP-Reservierungen).

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) und wählen Sie **Restore**.
2. Wählen Sie **Entire VM**.
3. Wählen Sie im Schritt **Mode** **Restore to the original location**. Der Text darunter sagt, ob die VM dort noch
   existiert.
4. Wenn sie noch existiert, haken Sie **Replace the existing VM if it still exists** an. Die alte VM wird
   heruntergefahren und umbenannt, und ihre Jobs sichern danach die wiederhergestellte VM.
5. Nur wenn Sie die alte VM nicht behalten wollen, haken Sie **Delete the replaced VM and its disks after a successful
   restore** an.
6. Wählen Sie **Next**. Der Schritt **Target** zeigt den ursprünglichen Speicher; hier können Sie ihn nicht ändern.
7. Wählen Sie **Next**. Die VM behält ihre Netzwerke und MAC-Adressen.
8. Haken Sie optional **Power on the VM after the restore** an.
9. Wählen Sie **Next** und prüfen Sie die **Summary**.
10. Wählen Sie **Restore**.

Was mit der vorhandenen VM geschieht:
- Sie wird heruntergefahren und in `<name> (replaced <time>)` umbenannt. Sie bleibt erhalten, außer Sie haben gewählt,
  sie zu löschen.
- Sie hat dieselben MAC-Adressen wie die wiederhergestellte VM. Starten Sie nicht beide gleichzeitig.
- Die wiederhergestellte VM bekommt eine neue VM-ID. Ihre Backup-Jobs sichern danach die wiederhergestellte VM,
  beginnend mit einem Vollbackup; das Session-Log nennt jeden Job.

Existiert die VM dort nicht mehr, wird sie mit ihrem Namen, ihrer BIOS-UUID und ihren MAC-Adressen neu angelegt.

Unter Hyper-V kommen die Datenträger der wiederhergestellten VM in einen neuen Ordner neben dem des Originals, und eine
geclusterte VM wird wieder eine Rolle des Clusters. Die ersetzte VM bleibt ebenfalls eine Rolle, offline, unter ihrem
neuen Namen.

Ein späterer Restore aus einem älteren Restore-Point behandelt die jetzt genutzte VM als Original, nicht die umbenannte.

> [!IMPORTANT]
> Eine laufende VM mit demselben Namen, die nicht das Original ist (zum Beispiel eine, die Sie als Ersatz von Hand
> angelegt haben), stoppt den Restore, bevor etwas geschrieben wird. Stellen Sie an einem neuen Ort wieder her, oder
> fahren Sie diese VM vorher herunter oder benennen Sie sie um. Eine ausgeschaltete VM ergibt nur eine Warnung.

## Schnelles Zurücksetzen unter vSphere {#quick-rollback-on-vsphere}

Für eine vSphere-VM, die noch existiert, schreibt das schnelle Zurücksetzen (Quick Rollback) nur die Blöcke zurück, die
sich seit dem Restore-Point geändert haben. Bei großen Datenträgern dauert das Minuten statt Stunden. Nutzen Sie es für
Änderungen im Gast, etwa ein fehlgeschlagenes Update oder Ransomware, nicht für beschädigten Speicher.

1. Wählen Sie im Schritt **Mode** **Restore to the original location**.
2. Haken Sie **Quick rollback: write back into the existing VM only what changed since the restore point** an.
3. Haken Sie optional **Keep the safety snapshot instead of removing it** an.
4. Wählen Sie **Next**, bis Sie die **Summary** erreichen.
5. Wählen Sie **Restore**.

Die VM wird heruntergefahren und ein Sicherheits-Snapshot wird erstellt. Die
[Änderungsverfolgung (CBT)](glossary.md#cbt) sagt, welche Blöcke sich geändert haben, und nur diese werden aus dem
Restore-Point geschrieben. Schlägt etwas fehl, kehrt die VM zum Sicherheits-Snapshot zurück. Lief die VM vorher, wird
sie danach wieder gestartet.

Das schnelle Zurücksetzen braucht die VM mit denselben Datenträgern in derselben Größe und eine seit dem Restore-Point
eingeschaltete Änderungsverfolgung. Danach wird die Änderungsverfolgung zurückgesetzt, sodass das nächste Backup die
Datenträger vollständig liest.

> [!WARNING]
> Für Domain Controller wird das schnelle Zurücksetzen nicht angeboten: Active Directory würde nicht bemerken, dass der
> Domain Controller in der Zeit zurückgegangen ist. Stellen Sie ihn stattdessen vollständig wieder her.

## Schnelles Zurücksetzen unter Hyper-V {#quick-rollback-on-hyper-v}

Für eine Hyper-V-VM, die noch existiert, funktioniert das schnelle Zurücksetzen wie unter vSphere: Nur was sich seit dem
Restore-Point geändert hat, wird in dieselbe VM zurückgeschrieben.

1. Wählen Sie im Schritt **Mode** **Restore to the original location**.
2. Haken Sie **Quick rollback: write back into the existing VM only what changed since the restore point** an.
3. Haken Sie optional **Keep the safety checkpoint instead of removing it** an.
4. Wählen Sie **Next**, bis Sie die **Summary** erreichen.
5. Wählen Sie **Restore**.

Die VM wird heruntergefahren (ausgeschaltet, wenn sie sich nicht herunterfahren lässt) und ein Standard-Prüfpunkt namens
`backdafuckup rollback safety checkpoint` wird erstellt. [RCT](glossary.md#rct) sagt, welche Bereiche sich seit dem
Restore-Point geändert haben, und nur diese werden aus dem Restore-Point in die Dateien geschrieben, die die VM nach dem
Prüfpunkt nutzt.

Gibt es seit dem Restore-Point keine Änderungsdaten, werden die Datenträger stattdessen mit ihm verglichen, und nur was
abweicht, wird geschrieben. Das ist nach einem früheren schnellen Zurücksetzen der Fall oder wenn die
Änderungsverfolgung der VM zurückgesetzt wurde. Die Datenträger werden dann einmal auf dem Host gelesen, es dauert also
länger.

Danach wird die Änderungsverfolgung zurückgesetzt, sodass das nächste Backup die Datenträger vollständig liest. Dann
wird der Sicherheits-Prüfpunkt entfernt: Hyper-V führt das Zurücksetzen in die Datenträger zusammen. Lief die VM vorher,
wird sie wieder gestartet.

Schlägt vorher etwas fehl, wird der Sicherheits-Prüfpunkt angewendet: Die VM ist wie vor dem Zurücksetzen und bleibt
ausgeschaltet.

Das schnelle Zurücksetzen braucht die VM mit denselben VHDX-Datenträgern in derselben Größe. Prüfpunkte, die die VM
schon hatte, bleiben; ein gespeicherter Zustand wird verworfen. Behalten Sie den Sicherheits-Prüfpunkt, löschen Sie ihn
im Hyper-V-Manager, sobald Sie ihn nicht mehr brauchen: Bis dahin läuft die VM auf ihm. Wie unter vSphere wird das
schnelle Zurücksetzen für Domain Controller nicht angeboten.

## Eine VM mit ihrem Arbeitsspeicher fortsetzen {#resume-a-vm-with-its-memory}

XCP-ng-Restore-Points mit dem Chip **RAM** enthalten auch den Arbeitsspeicher der VM. Die VM kann dann dort weitermachen,
wo sie beim Backup war, mit ihren Programmen, Sitzungen und Caches, statt zu booten.

1. Wählen Sie im Schritt **Mode** unter **Memory** **Resume with memory: the VM continues where it was at the backup**.
2. Fahren Sie fort wie für den ursprünglichen oder einen neuen Ort.
3. Haken Sie im Schritt **Network** **Resume the VM after the restore** an. Ohne das bleibt die VM
   suspendiert, und Sie können sie später in Xen Orchestra fortsetzen.

Beachten Sie:
- Die VM lässt sich nur in dem Pool fortsetzen, in dem sie gesichert wurde, denn ihr Arbeitsspeicher braucht dieselbe
  Art von CPUs.
- Eine Kopie an einem neuen Ort wird ohne Netzwerkverbindungen fortgesetzt: Ihre NICs werden entfernt, weil ihr
  Arbeitsspeicher die Adressen und offenen Verbindungen des Originals enthält. Fügen Sie eine NIC hinzu, zum Beispiel in
  einem isolierten Netzwerk, sobald sie verbunden werden darf.
- Am ursprünglichen Ort behält die VM ihre Netzwerke und MAC-Adressen.
- Lässt sich die VM nicht suspendiert anlegen, schlägt der Restore fehl und entfernt, was er angelegt hat. Stellen Sie
  stattdessen mit **Boot from the disks (cold start)** wieder her.

> [!WARNING]
> Setzen Sie nie einen Domain Controller fort: Er würde sein Verzeichnis vom Stand des Backups aus weiterführen, ohne
> dass Windows einen Restore bemerkt. Der Assistent bietet für VMs, die er als Domain Controller kennt, nur einen
> Kaltstart an. Bei einer VM, die nie den Agenten hatte und nie mit Gastverarbeitung gesichert wurde, kann er das nicht
> erkennen.

## Einen Computer als VM wiederherstellen {#restore-a-computer-as-a-vm}

Ein physischer Windows-Computer kommt als neue VM in einem XCP-ng-Pool, einem vCenter oder unter Hyper-V zurück. Der
Computer selbst bleibt unberührt. Sie brauchen die globale Rolle Restore operator: Die VM kommt in einen Pool, ein
vCenter oder auf einen Hyper-V-Host Ihrer Wahl. Mit der Rolle auf einer Objektgruppe stellen Sie stattdessen die Dateien des Computers wieder her
([Dateien und Ordner](file-restore.md)).

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) des Computers und wählen Sie **Restore**.
2. Wählen Sie **As a VM (XCP-ng, vSphere or Hyper-V)**. Der Assistent **Restore Computer as VM** öffnet sich.
3. Prüfen Sie im Schritt **Hardware** **CPUs** und **Memory (GiB)**. Es sind die Werte des Computers.
4. Wählen Sie für ein vCenter als Ziel den **Disk controller** und den **Network adapter**. Die
   automatische Wahl sind Treiber, die Windows schon hat.
5. Lassen Sie **Adapt Windows to boot on the VM's disk controller** eingeschaltet.
6. Wählen Sie **Next**.
7. Wählen Sie das Ziel unter **Target pool, vCenter or Hyper-V**.
8. Prüfen Sie den **VM name**. Es ist der Name des Computers mit angehängtem `-vm`.
9. Wählen Sie optional einen **Host**.
10. Wählen Sie für ein vCenter den **VM folder** und den **Resource pool**.
11. Wählen Sie den Speicher für jeden Datenträger.
12. Wählen Sie **Next**.
13. Wählen Sie ein Netzwerk für jeden Netzwerkadapter des Computers.
14. Lassen Sie **Connect the network at the first start** ausgeschaltet, solange der Computer läuft.
15. Wählen Sie **Next** und prüfen Sie die **Summary**.
16. Wählen Sie **Restore**.

Was die VM bekommt:
- Die Firmware des Computers (UEFI oder BIOS) und Secure Boot, wenn er es hatte, außer sein Bootmanager braucht ein
  Zertifikat, das den Standardschlüsseln des Ziels fehlt (siehe
  [Secure Boot, UEFI-Variablen und vTPM](#secure-boot-uefi-variables-and-vtpm)).
- Neue MAC-Adressen. Ihre Netzwerkadapter starten ohne Datenverkehr, außer Sie haben sie verbunden: Unter vSphere sind
  sie getrennt (verbinden Sie sie in vCenter); unter XCP-ng lassen sie keinen Verkehr durch, bis Sie ihren Locking Mode
  in Xen Orchestra auf network default stellen; unter Hyper-V starten sie ohne Switch (verbinden Sie sie im
  Hyper-V-Manager).
- Mit eingeschalteter Boot-Anpassung startet Windows die Treiber virtueller Datenträger-Controller. Ohne sie hält ein
  Windows, das nur seinen eigenen Controller kannte (NVMe, RAID), mit INACCESSIBLE_BOOT_DEVICE an. Das Backup selbst
  wird nicht verändert.
- Ein Domain Controller wird so markiert, dass er Active Directory beim ersten Start nicht autoritativ wiederherstellt.

Unter XCP-ng:
- Die VM entsteht aus der Vorlage des Pools für ihre Windows-Version. Windows sieht seine Datenträger als emulierte
  IDE-Datenträger, bis die XCP-ng-Gasttools installiert sind.
- Secure Boot braucht die UEFI-Zertifikate des Pools. Ein Administrator installiert sie mit `secureboot-certs install`
  auf dem Pool; ohne sie startet die VM ohne Secure Boot, mit einer Warnung.
- Datenträger über 2040 GiB passen nicht auf VHD-Speicher.

Unter vSphere brauchen der Datenträger-Controller VMware Paravirtual und der Netzwerkadapter VMXNET3 die VMware Tools auf
dem Computer vor dem Backup.

Unter Hyper-V:
- Ein UEFI-Computer wird eine VM der Generation 2 mit seinen Datenträgern am synthetischen SCSI-Controller, die
  Bootplatte zuerst. Ein BIOS-Computer wird eine VM der Generation 1, die von IDE bootet; seine übrigen Datenträger
  hängen an SCSI.
- Secure Boot nutzt die Vorlage für Windows. Die VM bekommt den synthetischen Netzwerkadapter. Windows hat die Treiber
  für beides, und die Boot-Anpassung startet den SCSI-Treiber beim Booten.
- Die Auswahl von **Disk controller** und **Network adapter** gilt hier nicht.

## Eine VM von Tape wiederherstellen {#restore-a-vm-from-tape}

Ein Restore-Point, dessen Kopie auf Tape liegt, lässt sich direkt von dort wiederherstellen, auch wenn die Kopie auf
Disk nicht mehr existiert. Sie brauchen die globale Rolle Restore operator.

1. Öffnen Sie **Storage Hardware → Tape** und den Reiter **On tape**.
2. Wählen Sie **Restore VM…** in der Zeile des Restore-Points. Der Assistent **Restore Entire VM from Tape** öffnet sich.
3. Gehen Sie die Schritte durch wie für einen [neuen Ort](#restore-to-a-new-location) oder den
   [ursprünglichen Ort](#restore-to-the-original-location).

Der Server liest den Restore-Point zuerst vom Tape in einen Cache auf seinem eigenen Datenträger, gibt das Laufwerk frei
und stellt die VM dann von dort wieder her. Der Cache braucht die Größe der Kopie plus 5 % an freiem Platz; mit weniger
schlägt die Session sofort fehl und sagt das. Ein Tape, das nicht in der Library ist, wird angefordert.

Einem Repository wird nichts hinzugefügt. Um den Restore-Point zu behalten oder um Dateien, Datenbanken oder
Kubernetes-Namespaces aus ihm wiederherzustellen, holen Sie die Kopie stattdessen mit **Bring back…** in ein Repository
zurück (siehe [Tape](tape.md)).

## Domain Controller {#domain-controllers}

Ein wiederhergestellter Domain Controller bekommt eine neue VM-Generation-ID. Bei seinem ersten Start stellt Windows
Active Directory nicht autoritativ wieder her und übernimmt die neueren Änderungen von den anderen Domain Controllern.
Eine Kopie neben dem Original hat denselben Namen, dieselben Adressen und dasselbe Computerkonto: Verbinden Sie sie nur
mit einem isolierten Netzwerk. Der Assistent warnt vor beidem. Lesen Sie
[Einen ganzen Domain Controller wiederherstellen](active-directory.md#restore-a-whole-domain-controller), bevor Sie
einen wiederherstellen.

Einzelne Benutzer, Gruppen oder Gruppenrichtlinien kommen zurück, ohne die VM wiederherzustellen: siehe
[Active Directory](active-directory.md).

## Datenträger, die nicht im Restore-Point sind {#disks-not-in-the-restore-point}

Einem Restore-Point können einige Datenträger der VM fehlen: Datenträger, die der Job auslässt (siehe
[Einstellungen je VM](backup-jobs.md#settings-per-vm)), Datenträger mit der Markierung `[NOBAK]` und vSphere-Datenträger,
von denen sich kein Snapshot machen lässt. Der Schritt **Target** nennt sie unter **Disks not in the restore point**.
- Standardmäßig legt der Restore sie leer in ihrer ursprünglichen Größe an: auf ihrem ursprünglichen Speicher, sonst
  neben den wiederhergestellten Datenträgern.
- **Leave out disks that are not in the backup** stellt die VM ohne sie wieder her. Eine Linux-VM, die sie beim Booten
  einhängt, braucht für sie `nofail` in `/etc/fstab`, sonst hält sie beim Booten an.
- Eine VM, die mit ihrem Arbeitsspeicher fortgesetzt wird, bekommt jeden Datenträger, den sie hatte; der Schalter ist
  dann aus.

Der Assistent warnt, wenn dem Restore-Point der Datenträger fehlt, von dem die VM startet: Die wiederhergestellte VM
startet nicht. Er warnt auch, wenn ein Restore am ursprünglichen Ort die VM ersetzt: Die Daten der Datenträger, die
nicht im Restore-Point sind, liegen dann nur noch auf der ersetzten VM, bis Sie sie löschen.

## Secure Boot, UEFI-Variablen und vTPM {#secure-boot-uefi-variables-and-vtpm}

Eine UEFI-VM bewahrt ihre [UEFI-Variablen](glossary.md#uefi-variables) auf: die Secure-Boot-Schlüssel und die
Booteinträge. Ein [vTPM](glossary.md#vtpm) hält Schlüssel des Gasts, etwa die von BitLocker und Windows Hello. Ein
Backup sichert sie, soweit die Plattform es zulässt, mit der Konfiguration der VM im Repository (verschlüsselt, wenn das
Repository verschlüsselt ist). Ein Restore schreibt sie vor dem ersten Start der VM zurück, sodass sie so bootet wie das
Original. Der Restore-Assistent und Instant Recovery zeigen unter dem Namen der VM, was der Restore-Point enthält:
**UEFI variables: saved** oder **not saved** und **vTPM: yes** mit dem Key Provider.

Was ein Backup sichert und ein Restore zurückbringt:
- **vSphere:** die NVRAM-Datei der VM mit ihren UEFI-Variablen. Ein vTPM braucht ein verschlüsseltes VM-Verzeichnis;
  dessen NVRAM-Datei wird so gesichert, wie der Host sie speichert, verschlüsselt, zusammen mit dem gekapselten
  Schlüssel der VM.
  - Ein Restore bringt ein verschlüsseltes VM-Verzeichnis mit seinem ursprünglichen Schlüssel zurück, wenn der
    [Key Provider](glossary.md#key-provider) diesen Schlüssel noch hat. Die UEFI-Variablen kommen zurück, und der vTPM
    behält seinen Inhalt.
  - Sonst bekommt die VM einen neuen, leeren vTPM, ihr VM-Verzeichnis verschlüsselt vom ursprünglichen Key Provider
    oder vom Standard-Key-Provider, wenn vCenter den ursprünglichen nicht mehr kennt. Sie startet mit neuen
    UEFI-Variablen, den ESXi-Standardwerten.
  - Die Datenträger werden in beiden Fällen unverschlüsselt wiederhergestellt.
  - Beide Wege brauchen eigene Rechte (siehe [VMs mit vTPM](permissions.md#vms-with-a-vtpm)). Ohne sie nimmt der
    Restore den nächsten möglichen Weg, bis hin zu gar keinem vTPM, und sagt das im Session-Log.
- **XCP-ng:** Die UEFI-Variablen sind Teil der Konfiguration der VM, die jedes Backup sichert, auch in älteren
  Restore-Points. Ein Restore bringt sie zurück. Der Inhalt eines vTPM wird nicht gesichert; der Restore warnt.
- **Hyper-V:** die [Gastzustandsdatei](glossary.md#guest-state-file) des Recovery-Checkpoints, die die UEFI-Variablen
  und den vTPM enthält. Bei einer VM mit vTPM sichert das Backup auch die Konfiguration des Checkpoints.
  - Ein Restore bringt die UEFI-Variablen zurück.
  - Der vTPM behält seinen Inhalt auf einem Host, der den Key-Protector-Guardian des Originals hat: dem Host, auf dem
    die VM lief, oder Hosts, die dessen Guardian-Zertifikate teilen. Eine solche VM startet nur auf diesen Hosts; in
    einem Cluster braucht ein Failover oder eine Livemigration den Guardian auf jedem Knoten.
  - Auf anderen Hosts bekommt die VM einen neuen Key Protector und einen neuen, leeren vTPM, mit einer Warnung.

Restore-Points von bevor die UEFI-Variablen gesichert wurden enthalten keine (außer unter XCP-ng), Computer ebenso
wenig. Die VM startet dann mit den Standardschlüsseln und Booteinträgen der Plattform; Windows und Linux booten über
ihren Fallback-Bootloader.

> [!IMPORTANT]
> Wenn der Inhalt eines vTPM nicht zurückkommt, fragt BitLocker beim ersten Start unter Umständen nach seinem
> Wiederherstellungsschlüssel. Halten Sie ihn bereit. An das TPM gebundene Schlüssel, etwa PINs von Windows Hello und
> Zertifikate, müssen neu eingerichtet werden.

### Secure Boot vom Restore ausgeschaltet {#secure-boot-turned-off-by-the-restore}

Windows ersetzt seinen Bootmanager durch einen, der von der Windows UEFI CA 2023 signiert ist, und trägt dieses
Zertifikat in die Secure-Boot-Datenbank (db) unter den UEFI-Variablen der VM ein. Eine VM, die ohne eigene
UEFI-Variablen wiederhergestellt wird, startet mit den Standardschlüsseln der Plattform. Fehlt ihnen das Zertifikat,
startet die VM mit Secure Boot nicht.

Kann ein Restore der VM ihre eigenen UEFI-Variablen nicht geben, liest er daher den Bootmanager von der
EFI-Systempartition des Restore-Points. Ist er von der Windows UEFI CA 2023 signiert und fehlt den Standardschlüsseln
des Ziels das Zertifikat, wird die VM mit Secure Boot aus angelegt, und das Session-Log warnt und nennt den Grund. Die
Standardschlüssel sind:
- vSphere: die einer neuen ESXi-VM, bei denen das Zertifikat immer als fehlend gilt;
- XCP-ng: die UEFI-Zertifikate des Pools (seine eigenen, wenn gesetzt), wenn deren db es nicht enthält;
- Hyper-V: die Secure-Boot-Vorlage von Hosts älter als Windows Server 2025 (Build 26100). Die Vorlagen von Windows
  Server 2025 enthalten es, dort bleibt Secure Boot also an.

Das gilt für Restores, für Instant Recovery und für Computer, die als VM wiederhergestellt werden. Lässt sich die
EFI-Systempartition nicht lesen, bleibt Secure Boot wie gesichert, und das Log sagt das. Ein schnelles Zurücksetzen
behält die eigenen UEFI-Variablen der VM.

### Secure Boot wieder einschalten {#turn-secure-boot-on-again}

Fügen Sie das Zertifikat aus Windows heraus zur db der VM hinzu und schalten Sie dann Secure Boot ein. Sie brauchen ein
Administratorkonto im Gast.

1. Fahren Sie die VM herunter. Ist Secure Boot noch an, schalten Sie es aus: unter vSphere in den Einstellungen der VM
   unter VM Options → Boot Options; unter Hyper-V mit `Set-VMFirmware -VMName <name> -EnableSecureBoot Off`; unter
   XCP-ng mit `xe vm-param-set uuid=<VM uuid> platform:secureboot=false`.
2. Starten Sie die VM und melden Sie sich in Windows als Administrator an.
3. Hängen Sie das signierte db-Update, das Windows mitbringt, `C:\Windows\System32\SecureBootUpdates\dbupdate2024.bin`,
   an die db an. Es ist mit der Microsoft KEK CA 2011 signiert, die die Standardschlüssel enthalten. Führen Sie dies in
   einer PowerShell als Administrator aus; es meldet, ob die Firmware das Update angenommen hat:

   ```powershell
   $file = "$env:SystemRoot\System32\SecureBootUpdates\dbupdate2024.bin"
   Add-Type -Namespace Uefi -Name Native -MemberDefinition @'
   [DllImport("ntdll.dll")]
   public static extern int RtlAdjustPrivilege(int privilege, bool enable, bool currentThread, out bool wasEnabled);
   [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
   public static extern bool SetFirmwareEnvironmentVariableExW(
       string name, string guid, byte[] value, int size, int attributes);
   '@
   # SeSystemEnvironmentPrivilege (22) allows writing UEFI variables.
   $enabled = $false
   $status = [Uefi.Native]::RtlAdjustPrivilege(22, $true, $false, [ref]$enabled)
   if ($status -ne 0) { throw ("SeSystemEnvironmentPrivilege: NTSTATUS 0x{0:X8}" -f $status) }
   $update = [IO.File]::ReadAllBytes($file)
   # 0x67: non-volatile, boot service and runtime access, time-based authenticated write, append.
   $ok = [Uefi.Native]::SetFirmwareEnvironmentVariableExW(
       'db', '{d719b2cb-3d3a-4596-a3bc-dad00e67656f}', $update, $update.Length, 0x67)
   $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
   if ($ok) { 'The certificate was appended to the db.' } else { throw "Writing the db failed: Win32 error $err" }
   ```

   Verwenden Sie nicht `DBUpdate1P2023.bin` aus demselben Ordner: Es ist mit der KEK CA 2023 signiert, die älteren
   Standardschlüsseln fehlt. Die geplante Aufgabe `\Microsoft\Windows\PI\Secure-Boot-Update` tut das nicht, solange
   Secure Boot aus ist.
4. Fahren Sie die VM herunter, schalten Sie Secure Boot wieder ein und starten Sie sie. Windows startet mit seinem
   Bootmanager von 2023.

Stattdessen können Sie die VM erneut dort wiederherstellen, wo die Standardschlüssel das Zertifikat enthalten: in einen
XCP-ng-Pool, auf dem ein Administrator aktuelle Zertifikate mit `secureboot-certs install` installiert hat, oder auf
einen Hyper-V-Host mit Windows Server 2025. Der Restore lässt Secure Boot dann an.

## Was ein Hyper-V-Restore auslässt {#what-a-hyper-v-restore-leaves-out}

Diese Dinge werden unter Hyper-V nicht wiederhergestellt:
- Pass-through-Datenträger (sie sind nicht im Backup; das Log nennt sie);
- der Inhalt eines vTPM auf einem Host ohne den Key-Protector-Guardian des Originals, und auf jedem Host aus
  Restore-Points von bevor der Gastzustand gesichert wurde (siehe
  [Secure Boot, UEFI-Variablen und vTPM](#secure-boot-uefi-variables-and-vtpm));
- DVD-Laufwerke, Fibre-Channel-Adapter und der VM zugewiesene Geräte;
- die eigenen Checkpoints der VM, ihre automatischen Start- und Stopp-Aktionen und die Einstellungen ihrer
  Integrationsdienste.

Die wiederhergestellte VM bekommt die gesicherte Generation, die Secure-Boot-Vorlage, die UEFI-Variablen, die Zahl der
Prozessoren, den Arbeitsspeicher (mit dynamischem Arbeitsspeicher und seinen Grenzen), die Datenträger an ihren
Controllern, die Netzwerkadapter mit ihrem VLAN und die Startreihenfolge mit dem ersten Datenträger zuerst.

Die Netzwerkadapter behalten die Geräte-IDs, unter denen der Gast sie kennt. So behält der Gast ihre Einstellungen, etwa
eine statische IP-Adresse. Restore-Points von bevor das gesichert wurde haben sie nicht: Der Gast findet dann neue
Adapter und startet mit einer automatischen Adresse; setzen Sie die Adresse im Gast neu. Eine Kopie, deren Netzwerk Sie
verbinden, während das Original läuft, hat ebenfalls die statische IP-Adresse des Originals.

## Was ein vSphere-Restore auslässt {#what-a-vsphere-restore-leaves-out}

Diese Dinge werden unter vSphere nicht wiederhergestellt:
- Tags und benutzerdefinierte Attribute sowie Storage-Richtlinien;
- die UEFI-Variablen aus Restore-Points von bevor sie gesichert wurden, und die eines verschlüsselten VM-Verzeichnisses,
  dessen Schlüssel der Key Provider nicht mehr hat: Die VM startet mit den ESXi-Standardwerten, und Windows und Linux
  booten über ihren Fallback-Bootloader;
- der Inhalt eines vTPM, dessen Schlüssel der Key Provider nicht mehr hat, und der vTPM selbst in Restore-Points von
  bevor die UEFI-Variablen gesichert wurden (siehe
  [Secure Boot, UEFI-Variablen und vTPM](#secure-boot-uefi-variables-and-vtpm));
- die Verschlüsselung der Datenträger: Sie werden unverschlüsselt wiederhergestellt;
- CD-ROM-, USB- und serielle Geräte.

Die Datenträger bekommen neue UUIDs. Eine `/etc/fstab`, die einen Datenträger über
`/dev/disk/by-id/scsi-36000c29…` benennt, muss angepasst werden; eine, die Dateisysteme über ihre UUID benennt,
funktioniert.

## Nach dem Restore {#after-the-restore}

Die Session-Seite zeigt den Fortschritt und das Log; später finden Sie die Session unter **History** als VM-Restore.
Eine an einem neuen Ort wiederhergestellte VM ist eine gewöhnliche VM: Nehmen Sie sie in einen Backup-Job auf, wenn Sie
sie behalten (siehe [Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job)).

Lehnt der Host den Start der wiederhergestellten VM ab, etwa wegen zu wenig Arbeitsspeicher, endet die Session mit
einer Warnung, die den Grund des Hosts nennt; die VM und ihre Datenträger sind vollständig, starten Sie sie also
selbst, sobald die Ursache behoben ist.
