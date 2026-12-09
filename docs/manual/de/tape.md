---
audience: [administrator, operator, restore-operator]
group: back-up
order: 40
translated-from: 3831d7954913
---
# Tape

backdafuckup schreibt Kopien von Restore-Points auf Tape und holt sie zurück. Es steuert Tape-Libraries und einzelne
LTO-Laufwerke selbst; kein Treiber oder Werkzeug eines Herstellers ist nötig.

![Tape: eine Library mit zwei LTO-Laufwerken, ihre Slots mit Daten- und Reinigungskassetten und die Reiter für Medien, Pools, Tape-Jobs und was auf Tape liegt](images/tape.png)

- Administratoren fügen Libraries, Tape-Agenten, Media-Pools, Schlüssel und Tape-Jobs hinzu.
- Operatoren starten Tape-Jobs, laden, entladen, importieren und exportieren Kassetten, machen Inventuren und markieren
  Tapes.
- Restore operator holen Kopien zurück in ein Repository und stellen VMs direkt von Tape wieder her.

Sie brauchen eine Tape-Library oder ein einzelnes Laufwerk an SAS, Fibre Channel oder iSCSI, angeschlossen an den
Backup-Server, an einen Linux-Host mit einem [Tape-Agenten](#libraries-on-another-host-tape-agents) oder an einen
[Backup-Proxy](#libraries-on-a-backup-proxy), und Kassetten mit Barcode-Etiketten. Alles rund um Tape liegt unter
**Storage Hardware → Tape**.

## Die Geräte anschließen {#attach-the-devices}

- Unter Linux läuft der Dienst des Backup-Servers in der Gruppe `tape` und braucht kein root. Melden Sie sich mit
  `iscsiadm` an iSCSI-Targets an, bevor Sie die Library hinzufügen.
- Unter Windows sendet der Dienst die SCSI-Befehle selbst, über den Treiber des Geräts oder über den Adapter. Melden Sie
  sich mit dem Microsoft-iSCSI-Initiator an iSCSI-Targets an.
- Geräte werden an ihren Seriennummern erkannt. Wenn ein Neustart oder eine neue iSCSI-Anmeldung sie neu nummeriert,
  werden sie wiedergefunden.
- Ein Gerät kann nur in einem Programm geöffnet sein. Beenden Sie andere Werkzeuge, die es belegen (`mtx`, `tapeinfo`,
  andere Backup-Software). Die Fehlermeldung sagt dann, dass das Gerät anderswo geöffnet ist.

## Libraries an einem anderen Host: Tape-Agenten {#libraries-on-another-host-tape-agents}

Ein Tape-Agent läuft auf einem Linux-Host, dessen Laufwerke und Wechsler der Backup-Server selbst nicht erreicht, zum
Beispiel eine Library an SAS oder Fibre Channel eines anderen Servers. Er leitet die SCSI-Befehle weiter; die Library
arbeitet dann wie eine am Server angeschlossene. Der Agent verbindet sich ausgehend mit dem Server auf TCP 9555, sodass
auf seinem Host kein Port offen sein muss.

1. Tragen Sie die Serveradresse unter **Backup Infrastructure → Guest Agents**, Abschnitt **Settings**, ein.
2. Öffnen Sie **Storage Hardware → Tape** und den Reiter **Tape agents**.
3. Geben Sie den **Name of a new agent** ein, zum Beispiel seinen Hostnamen, und wählen Sie **Add tape agent**.
4. Die Konsole zeigt die Einstellungsdatei `agent.env` des Agenten mit seinem Verbindungstoken. Wählen Sie **Copy**. Sie
   wird nur dieses eine Mal gezeigt.
5. Holen Sie den Agenten: Laden Sie `backdafuckup-tape-agent-<version>-linux-x64.tar.gz` in der Version des Servers
   von [GitHub](https://github.com/erSitzt/backdafuckup/releases) herunter und entpacken Sie es in einen leeren Ordner
   (`tar -xzf backdafuckup-tape-agent-<version>-linux-x64.tar.gz`). Oder bauen Sie ihn aus dem Quellcode von
   backdafuckup mit `scripts/build-tape-agent.sh`. Beide Wege ergeben eine eigenständige Datei und ihre systemd-Unit.
6. Installieren Sie ihn auf dem Host:

   ```sh
   useradd --system --no-create-home --shell /usr/sbin/nologin backdafuckup-tape
   install -D -m 755 backdafuckup-tape-agent /opt/backdafuckup-tape-agent/backdafuckup-tape-agent
   install -D -m 600 agent.env /etc/backdafuckup-tape-agent/agent.env
   install -m 644 backdafuckup-tape-agent.service /etc/systemd/system/
   systemctl daemon-reload && systemctl enable --now backdafuckup-tape-agent
   ```

   Der Dienst läuft als eigener Benutzer in der Gruppe `tape`. `backdafuckup-tape-agent devices` listet, was er melden
   würde.
7. Fügen Sie die Library mit dem Agenten als Host hinzu (siehe [Eine Library hinzufügen](#add-a-library)).

Der Reiter **Tape agents** zeigt **Online**, solange ein Agent verbunden ist. Ist er weg, schlagen Aktionen an seinen
Libraries mit einer Meldung fehl, die sagt, seit wann und von wo er zuletzt gesehen wurde; er verbindet sich von selbst
neu. **New connect token…** im Menü des Agenten trennt ihn, bis seine `agent.env` das neue Token hat.

Jeder SCSI-Befehl geht über das Netzwerk zum Agenten. Aktualisieren Sie Tape-Agenten zusammen mit dem Server: Neuere
Agenten halten das Laufwerk auch über das Netzwerk im Streaming.

## Libraries an einem Backup-Proxy {#libraries-on-a-backup-proxy}

Eine Library an einem Backup-Proxy (ein physischer Server mit Fibre Channel oder SAS zur Library oder ein Linux-Proxy)
wird vom Proxy selbst bedient; dort ist kein Tape-Agent nötig. Tape ist auf jedem Proxy aus, bis Sie es einschalten.

1. Öffnen Sie **Backup Infrastructure → Backup Proxies**.
2. Wählen Sie den Tape-Knopf des Proxys (**Tape on**) und bestätigen Sie mit **Tape on**. Die Zeile des Proxys sagt
   dann, dass Tape an ist und ob seine Tape-Verbindung steht.
3. Fügen Sie die Library mit dem Proxy als Host hinzu (siehe [Eine Library hinzufügen](#add-a-library)).

Der Proxy öffnet kein Tape-Gerät, bis Sie es scannen oder eine Library es verwendet. Ein Laufwerk oder Wechsler, den ein
anderes Programm belegt, zum Beispiel der Tape-Dienst eines anderen Backup-Produkts, lässt sich nicht gleichzeitig
verwenden. Geben Sie backdafuckup auf einer Maschine, die auch ein anderes Produkt bedient, eigene Laufwerke und einen
eigenen Wechsler (eine Library-Partition). Tape lässt sich nicht ausschalten, solange Libraries den Proxy verwenden;
entfernen Sie sie zuerst.

Eine iSCSI-Library an einem Linux-Proxy (eine virtuelle Tape-Library oder eine iSCSI-Bridge):
1. Wählen Sie bei eingeschaltetem Tape **iSCSI tape library** in der Zeile des Proxys.
2. Geben Sie das **Portal** ein, zum Beispiel `192.0.2.40`, und wählen Sie **List targets**.
3. Wählen Sie den Wechsler und die Laufwerke der Library.
4. Wählen Sie **Show commands**, prüfen Sie die Befehle, dann wählen Sie **Connect**. Der Proxy meldet sich an und tut
   das bei jedem Start erneut.
5. Scannen Sie den Proxy unter **Add library**.

**Show disconnect** und **Disconnect** melden wieder ab; das wird abgelehnt, solange der Server Tape-Geräte des Proxys
verwendet. Lassen Sie nur den Initiator dieses Proxys an den Targets der Library anmelden. Verbinden Sie an einem
Windows-Proxy die Targets stattdessen als Favoriten im iSCSI-Initiator.

Wenn ein Proxy sowohl das Repository eines Restore-Points als auch die Library hält, lässt ein Tape-Job den Proxy die
Daten dieses Restore-Points selbst auf sein Laufwerk schreiben, ohne über den Backup-Server zu gehen. Siehe
[Backup-Proxys](proxies.md).

## Eine Library hinzufügen {#add-a-library}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Storage Hardware → Tape** und wählen Sie **Add library**.
2. Wählen Sie den **Host**: diesen Server, einen Tape-Agenten oder einen Proxy.
3. Wählen Sie **Scan for devices**. Die Konsole listet die Wechsler mit ihren Slots, Mail-Slots und Laufwerken sowie die
   einzelnen Laufwerke.
4. Wählen Sie den Wechsler oder ein einzelnes Laufwerk.
5. Prüfen Sie, welches Laufwerk in welchem Laufwerkselement sitzt. **named by the changer** ist sicher.
   **guessed: check it** bedeutet, dass der Wechsler seine Laufwerke nicht nennt und sie nach Seriennummer zugeordnet
   wurden: Korrigieren Sie die Zuordnung, wenn sie falsch ist.
6. Geben Sie einen **Name** ein und wählen Sie **Add**. Die erste Inventur läuft sofort.

Ein einzelnes Laufwerk wird genauso hinzugefügt, ohne Wechsler. Seine Kassetten legen Sie von Hand ein und nehmen sie
von Hand heraus; siehe [Einzelne Laufwerke](#standalone-drives).

## Mit einer Library arbeiten {#work-with-a-library}

Der Reiter **Libraries & drives** zeigt jede Library mit ihren Laufwerken, ihren Slots und ihren Mail-Slots. Die
Aktionen unten brauchen die Rolle Operator. Jede läuft als [Session](glossary.md#session) mit einem Log (**History**,
Typ **Tape library**); die Meldung nach dem Start hat **Show session**.

- **Inventory** liest in Sekunden, wo jede Kassette ist.
- **Scan every element (after the door was open)** im Menü der Library (**⋮**) lässt den Roboter zuerst jeden Slot
  prüfen. Das dauert bei einer großen Library Minuten.
- Um eine Kassette zu laden, wählen Sie ihre Kachel und dann **Load into** ein Laufwerk. Eine Kassette, die in diesem
  Laufwerk steckt, geht zuerst zurück in ihren Slot. Die Session wartet, bis das Laufwerk bereit ist.
- **Unload** spult die Kassette zurück, wirft sie aus und legt sie zurück in ihren Home-Slot (den Slot, aus dem sie
  kam).
- **Export to a mail slot** bewegt eine Kassette in einen freien Mail-Slot, um sie aus der Library zu nehmen.
- **Import from the mail slots** bewegt jede Kassette aus den Mail-Slots in einen Slot, in ihren Home-Slot, wenn der
  frei ist. In die Mail-Slots wird alle 30 Sekunden geschaut; die Library sagt dann, wie viele Kassetten dort warten,
  mit **Import**.

> [!NOTE]
> Eine neue LTO-9-Kassette wird beim ersten Laden kalibriert. Das dauert bis zu 2 Stunden. Reinigungskassetten werden
> nicht für Daten geladen.

Ein Laufwerk und der Roboter bedienen eine Aktion nach der anderen; andere warten der Reihe nach. Der Zustand des
Laufwerks zeigt **Busy** mit dem, der es hält, und denen, die warten, sonst **Loaded** oder **Empty**.

Im Menü der Library kann der Administrator die Library umbenennen (**Rename**) oder entfernen
(**Remove from the console**). Das Entfernen ändert nichts auf den Tapes; die Kassetten bleiben bekannt, und die
Library lässt sich wieder hinzufügen.

## Kassetten {#cartridges}

Der Reiter **Media** listet jede Kassette. Schränken Sie die Liste nach **Barcode** oder **Library** ein, oder auf
**Slots**, **Drives**, **Mail slots** oder **Offline** (bei der letzten Inventur nicht in der Library).

- Kassetten werden an ihrem Barcode erkannt. Bis eine Kassette in einem Laufwerk war, ergibt sich ihre Art aus dem
  Barcode: `CLN…` und `…CU` sind Reinigungskassetten, die LTO-Medien-IDs `LT` bis `LZ` sind [WORM](glossary.md#worm).
  Nach dem Laden entscheidet der Speicherchip der Kassette.
- Unter der Art zeigt die Liste den Zustand: den Pool und die Nummer in seinem Set mit **appendable** oder **full**,
  **expired**, **not read yet** oder **other data** (nicht von backdafuckup oder ein Set, das noch behalten wird).
- Eine Kassette ohne lesbares Barcode-Etikett wird bewegt, aber nicht verfolgt; die Inventur nennt ihren Slot.

Das Menü der Kassette (**⋮**) bietet mit der Rolle Operator:
- **Load into a free drive**, **Unload** und **Export to a mail slot**;
- **Read its label**: lädt die Kassette und liest, zu welchem Pool und Set sie gehört;
- **Mark free…**: Der nächste Lauf, der ein Tape braucht, überschreibt alles darauf. Geben Sie zur Bestätigung ihren
  Barcode ein;
- **Mark damaged…**: Sie wird nie wieder beschrieben; Kopien darauf kommen vielleicht nicht zurück.

## Media-Pools und Sets {#media-pools-and-sets}

Ein [Media-Pool](glossary.md#media-pool) sind die Tapes einer Library, die für einen Zweck verwendet werden. Kopien gehen
in das offene [Media-Set](glossary.md#media-set) des Pools. Chunks werden einmal pro Set geschrieben, sodass ein Restore
nur Tapes eines Sets braucht.

Einen Pool hinzufügen (Rolle Administrator):

1. Öffnen Sie den Reiter **Media pools** und wählen Sie **Add media pool**.
2. Geben Sie einen **Name** ein und wählen Sie die **Library**.
3. **New set:** wann ein neues Set beginnt und das alte abgeschlossen wird: **every run**, **daily**,
   **weekly (recommended)**, **monthly** oder **never (one growing set)**. Wochen beginnen am Montag. **Time zone** (ein
   IANA-Name wie `Europe/Berlin`) bestimmt, wann ein Tag, eine Woche oder ein Monat beginnt.
4. **Keep a set for:** die Tage, die ein abgeschlossenes Set behalten wird. Leer: für immer.
5. **Encryption:** **none**, **by the server (passphrase key)** oder **by the drive (LTO, key from the passphrase key)**,
   und der **Key** (siehe [Verschlüsselung und Schlüssel](#encryption-and-keys)).
6. **Take tapes out:** **never**, **when their set closes** oder **after every run**. Die Tapes kommen in die Mail-Slots,
   um anderswo gelagert zu werden.
7. Schalten Sie **WORM tapes only** ein, wenn der Pool nur WORM-Kassetten nehmen darf.
8. Lassen Sie die **Block size** auf **256 KiB (recommended)**. Sie lässt sich auf jedem Host und über iSCSI
   zurücklesen.
9. Wählen Sie **Save**.

Wie ein Pool seine Tapes verwendet:
- Ein Lauf schreibt an das letzte Tape des Sets an, solange es Platz hat. Dann nimmt er ein abgelaufenes Tape des Pools,
  ein freies, ein leeres oder eines, das noch nicht gelesen wurde. Neue Tapes bekommen beim ersten Gebrauch ein Label.
- Auf ein Tape mit anderen Daten (nicht von backdafuckup oder ein Set eines anderen Pools, das noch behalten wird) wird
  nie geschrieben.
- Ein abgeschlossenes Set läuft ab, wenn seine Tage vorbei sind. Seine Tapes bekommen ein neues Label, wenn der Pool
  Tapes braucht. WORM-Tapes werden nie wiederverwendet.
- Bekommt ein Tape eines abgelaufenen Sets ein neues Label oder wird es als frei markiert, verlassen die Kopien, die es
  brauchten, den Katalog und den Reiter **On tape**.
- Eine Datei wird nur dort begonnen, wo sie vor das Ende des Tapes passt. Eine Kopie, die das Ende erreicht, geht auf
  dem nächsten Tape weiter.

**Start a new set with the next run** im Menü des Pools (Rolle Operator) schließt das offene Set sofort ab. Das
abgeschlossene Set wird für die Aufbewahrung des Pools behalten.

## Verschlüsselung und Schlüssel {#encryption-and-keys}

- Durch den Server: backdafuckup verschlüsselt jeden Datensatz (AES-256). Tape-Labels und Datei-Header bleiben lesbar,
  Namen und Inhalte nicht.
- Durch das Laufwerk: Das LTO-Laufwerk verschlüsselt, mit dem Schlüssel, den backdafuckup ihm gibt. Stellen Sie die
  Library auf anwendungsverwaltete Verschlüsselung.

Ein Schlüssel entsteht aus einer Passphrase, die nie gespeichert wird. Der Server behält nur den daraus abgeleiteten
Schlüssel und zeigt seinen Fingerabdruck. Jedes Set bekommt daraus einen eigenen Schlüssel, und das Label jedes Tapes
nennt den Fingerabdruck.

Einen Schlüssel anlegen (Rolle Administrator):

1. Öffnen Sie den Reiter **Media pools**. Wählen Sie unter **Keys** **New key**.
2. Geben Sie einen **Key name** ein, die Passphrase unter **Passphrase** und noch einmal unter **Again**.
3. Wählen Sie **Create key**.
4. Wählen Sie **Key file (once)** und bewahren Sie die Datei getrennt von den Tapes auf. Die Konsole bietet sie nur
   einmal an.

> [!WARNING]
> Ohne die Passphrase oder die Schlüsseldatei lassen sich verschlüsselte Tapes nicht lesen, auch nicht von
> backdafuckup. Bewahren Sie beide sicher und getrennt von den Tapes auf.

Um Tapes eines anderen Servers zu lesen, oder nach einer verlorenen Datenbank, wählen Sie
**Existing key (tapes of another server, or after a lost database)**. Fügen Sie den Inhalt der Schlüsseldatei ein oder
geben Sie die Passphrase ein, und wählen Sie **Add key**. Eine Passphrase funktioniert erst, nachdem die Labels der
Tapes hier gelesen wurden (mit **Read its label** oder einem Neuaufbau des Katalogs), denn das Label sagt, wie der
Schlüssel entstanden ist.

Ein Schlüssel lässt sich nicht entfernen, solange ein Pool oder ein behaltenes Set ihn verwendet.

## Tape-Jobs {#tape-jobs}

Ein Tape-Job kopiert Restore-Points von Backup-Jobs in einen Media-Pool. Um einen anzulegen, brauchen Sie die Rolle
Administrator.

1. Öffnen Sie den Reiter **Tape jobs** und wählen Sie **Add tape job**.
2. Geben Sie einen **Name** ein und wählen Sie den **Media pool**.
3. **What:** **the newest restore point per VM (recommended)**, das von jeder VM den neuesten Restore-Point kopiert,
   den das offene Set noch nicht hat, oder **every new restore point**.
4. **From backup jobs:** die Jobs, deren Restore-Points kopiert werden.
5. Wann er läuft: **Run after** einem Backup-Job, ein **Schedule** (**daily** oder **weekly**, mit der Uhrzeit in seiner
   **Time zone** und bei wöchentlich den Tagen unter **On**) oder beides. Mit **none (on demand, or after a job)** läuft
   er nur nach einem Job oder von Hand.
6. Lassen Sie **Enabled** eingeschaltet und wählen Sie **Save**.

Um einen Tape-Job sofort zu starten, wählen Sie **Run now** auf dem Reiter **Tape jobs** oder den Play-Knopf in der
Liste **Tape jobs** auf **Backup Jobs**. Sie brauchen die Rolle Operator.

Ein Tape-Job kopiert auch die SQL-Server-Log- und Vollbackups jeder VM, deren Restore-Points im Set sind, ab dem
ältesten dieser Restore-Points. Jeder Lauf fügt die neueren hinzu, sodass ein Restore auf einen Zeitpunkt von Tape bis
zum letzten Lauf reicht.

Die Session zeigt jeden Restore-Point als Aufgabe; ihr Fortschritt ist der Anteil seiner neuen Daten, der geschrieben
ist. Das Log nennt jedes Tape, seine Nummer im Set und wie viel neu war. Der Katalog des Sets wird am Ende jedes Laufs
und vor jedem Tape-Wechsel auf Tape geschrieben.

## Eine Kopie zurückholen {#bring-a-copy-back}

Sie brauchen die Rolle Restore operator. Der Reiter **On tape** listet jede Kopie mit ihrer VM, ihrem Restore-Point,
den Tapes, auf denen sie liegt, und ihrem Set.

1. Wählen Sie **Bring back…** an der Kopie.
2. Wählen Sie das Repository unter **Into repository**.
3. Wählen Sie **Bring back**.

Die Kopie wird ein eigener Restore-Point, „Imported from tape“, der zu keinem Job gehört, sodass die Aufbewahrung eines
Jobs ihn nie löscht. Stellen Sie aus ihm wie aus jedem anderen Restore-Point wieder her (siehe [Restore](restore.md)).
Die SQL-Server-Backups der VM auf Tape ab diesem Restore-Point kommen mit zurück, für Restores auf einen Zeitpunkt.

- Die Tapes, die sie braucht, müssen in der Library sein. Mit **(offline)** markierte Tapes müssen zuerst importiert
  werden.
- Das Repository muss dieselbe Blockgröße verwenden wie das Repository, aus dem das Backup stammt; die Konsole sagt es,
  wenn nicht.
- Die Aufgabe der Session zeigt, wie viel von der Kopie gelesen ist.

## Eine VM direkt von Tape wiederherstellen {#restore-a-vm-directly-from-tape}

**Restore VM…** an der Kopie einer VM auf dem Reiter **On tape** öffnet den Restore-Assistenten für diese Kopie (siehe
[Eine ganze VM wiederherstellen](restore-vm.md)). Sie brauchen die globale Rolle Restore operator.

Der Server liest nur die Daten dieses Restore-Points vom Tape in einen Cache auf seinem eigenen Datenträger, gibt das
Laufwerk frei und stellt dann die VM aus dem Cache wieder her, wie aus einem Repository. Der Cache braucht die Größe der
Kopie plus 5 %; mit weniger freiem Platz schlägt die Session sofort fehl und sagt das. Der Cache wird am Ende gelöscht.

Einem Repository wird nichts hinzugefügt. Um den Restore-Point zu behalten, oder für Kubernetes-Namespaces, holen Sie
stattdessen die Kopie zurück.

## Einzelne Laufwerke {#standalone-drives}

Ein Media-Pool kann ein einzelnes Laufwerk verwenden. Tape-Jobs und Restores fragen dann bei jeder Kassette einen
Menschen.

- Die Aufforderung steht oben auf jeder Seite der Konsole (**Tape:** und was einzulegen ist) und im Log der Session,
  bis die richtige Kassette im Laufwerk ist. **Show session** öffnet die Session.
- Zum Schreiben fragt die Session nach dem letzten Tape des Sets mit Namen, solange es Platz hat, sonst nach einer
  leeren, freien oder abgelaufenen Kassette. Eine Kassette, die nicht passt, wird ausgeworfen, und die Aufforderung sagt,
  warum.
- Ein neues Tape bekommt einen Namen aus dem Pool, dem Set und seiner Nummer im Set. Das Log sagt, dass er auf die
  Kassette geschrieben werden soll; tun Sie das.
- Wenn ein Tape voll ist oder der Lauf endet, wirft das Laufwerk es aus. Nehmen Sie es heraus.
- Das Zurückholen einer Kopie fragt nach jedem Tape, das sie braucht, mit Namen, der Reihe nach. Ein falsches wird
  ausgeworfen und genannt.

Eine Session, die zu lange wartet, schlägt fehl. Wie lange sie wartet, steht in der
[Konfigurationsreferenz](configuration.md).

## Den Katalog nach einer verlorenen Datenbank neu aufbauen {#rebuild-the-catalog-after-a-lost-database}

Die Tapes beschreiben sich selbst. Ein neuer Server, oder einer, dessen Datenbank aus einem älteren Stand
wiederhergestellt wurde, bekommt seinen Tape-Katalog von ihnen zurück. Sie brauchen die Rolle Administrator für die
Schlüssel und die Library und die Rolle Operator für den Neuaufbau.

1. Zuerst die Schlüssel: Fügen Sie für verschlüsselte Sets jeden Schlüssel unter **Existing key** mit seiner
   Schlüsseldatei hinzu. Mit nur der Passphrase führen Sie den Neuaufbau einmal aus (er liest die Labels), fügen den
   Schlüssel hinzu und bauen dann erneut auf.
2. Fügen Sie die Library mit **Add library** wieder hinzu und legen Sie die Tapes ein; die Inventur findet sie.
3. Wählen Sie im Menü der Library (**⋮**)
   **Rebuild the catalog from the tapes (lost database, tapes of another server)**. Eine Session liest das Label jedes
   Tapes, das der Katalog nicht kennt, dann den neuesten Katalog jedes unbekannten Sets und die danach geschriebenen
   Kopien.

Was zurückkommt: der Pool (mit Standardregeln angelegt, wenn er weg ist: Prüfen Sie, wann er neue Sets beginnt und wie
lange er sie behält), das Set (abgeschlossen, ab jetzt für die Aufbewahrung des Pools behalten), seine Tapes (die nicht
in der Library befindlichen als offline) und seine Kopien auf dem Reiter **On tape**. Tape-Jobs stehen nicht auf Tape:
Legen Sie sie neu an.

Ein Set, dessen letztes Tape nicht in der Library ist, kommt so weit zurück, wie die Tapes dort es kennen; importieren
Sie die anderen und bauen Sie erneut auf. Ein Set, das mit einem Schlüssel verschlüsselt ist, den dieser Server nicht
hat, nennt das Log mit dem Fingerabdruck des Schlüssels. Lesen Sie bei einem einzelnen Laufwerk die Tapes mit
`bdfu-tape-recover`.

Der Neuaufbau liest nur Tapes, die der Katalog nicht kennt. Ein Tape, das er als leer, frei oder zu einem bekannten Set
gehörig führt, das aber seitdem beschrieben wurde (von einem anderen Server, oder nach dem Stand, aus dem die Datenbank
zurückkam), liest er nicht erneut: Wählen Sie zuerst im Menü dieser Kassette **Read its label** und bauen Sie dann
erneut auf.

## Tapes ohne den Server lesen: bdfu-tape-recover {#read-tapes-without-the-server-bdfu-tape-recover}

`bdfu-tape-recover` liest backdafuckup-Tapes mit nichts als einem Laufwerk und, falls vorhanden, einem Wechsler.
Verwenden Sie es, wenn der Backup-Server weg ist, oder für ein einzelnes Laufwerk. Jedes Release hat es als eine Datei
für Linux (`bdfu-tape-recover-<version>-linux-x64`, mit `chmod +x` ausführbar gemacht) und eine für Windows
(`bdfu-tape-recover-<version>-win-x64.exe`); die Beispiele nennen es `bdfu-tape-recover`. Sie können beide auch aus dem
Quellcode von backdafuckup mit `scripts/build-tape-recover.sh` bauen.

```sh
bdfu-tape-recover devices
bdfu-tape-recover catalog --barcode BDF002L9 --passphrase-file pass.txt
bdfu-tape-recover restore --copy 01a1e649 --barcode BDF002L9 --key-file key.json --to-repository /mnt/restore/repo
bdfu-tape-recover restore --copy 01a1e649 --to-images /mnt/restore/images
```

- `devices` listet die Laufwerke und Wechsler, `inventory` die Slots des Wechslers, `catalog` die Tapes und Kopien des
  Sets.
- Geben Sie `catalog` das höchste Tape des Sets: Es enthält den Katalog des ganzen Sets.
- `restore` lädt die Tapes, die es braucht, mit dem Wechsler oder fragt nach jedem mit Namen. Es schreibt eine Kopie in
  ein Repository-Verzeichnis oder ihre Datenträger als Raw-Images.
- Für verschlüsselte Sets nimmt es die Schlüsseldatei (`--key-file`), eine Passphrase-Datei (`--passphrase-file`), die
  Umgebungsvariable `BDFU_TAPE_PASSPHRASE` oder eine Eingabeaufforderung und prüft den Schlüssel gegen den
  Fingerabdruck auf dem Tape.
- Fügen Sie ein Repository-Verzeichnis, das es geschrieben hat, in der Konsole wie jedes andere Repository hinzu; seine
  Restore-Points kommen mit (siehe [Repositories](repositories.md)).
