---
audience: [everyone]
group: back-up
order: 50
translated-from: ac808c5b6b8f
---
# History und Sessions

Jeder Lauf von etwas ist eine [Session](glossary.md#session): ein Backup, ein Restore, eine Kopie, ein Wartungslauf, ein
Tape-Job oder eine Library-Aktion. **History** listet sie alle mit ihren Kennzahlen und ihrem Log. Jede globale Rolle
kann sie lesen, ab Read-only aufwärts. Mit Rollen nur auf Objektgruppen sehen Sie die Sessions, die Sie gestartet haben,
und die der VMs und Computer Ihrer Gruppen. Ein SQL publisher öffnet die Sessions seiner Bereitstellungen und Exporte
über **SQL Server**.

## Eine Session finden {#find-a-session}

Öffnen Sie **History**. Die Seite listet die Sessions, die neuesten zuerst, und aktualisiert sie, während sie laufen.

![Die Seite History: jede Session mit ihrem Zustand, Start, ihrer Dauer, den verarbeiteten und übertragenen Daten und ihrem Datenpfad in einer Zeile](images/history.png)

- **Search** findet Sessions über ihren Namen.
- **State** zeigt **All**, **Failed or warning**, nur **Failed** oder nur **Running** Sessions.
- **Type** zeigt eine Art von Session (siehe [Session-Typen](#session-types)).

Die Liste zeigt 50 Sessions auf einmal; der Knopf darunter zeigt die nächsten 50. Sie lädt die neuesten 200 Sessions;
um weiter zurückzugehen, wählen Sie **Load older sessions**.

Jede Zeile zeigt:
- den Namen der Session, ihre Art und ihre Zeit und bei Sessions mit einem [Datenpfad](#the-data-path) ihren
  Hauptweg, die durchschnittliche Rate von der Quelle und den Engpass;
- ihren **State**, wann sie begann (**Started**), und ihre **Duration**;
- **Processed**, **Read**, **Transferred**, **Rate**, **Dedupe** und **Compression** (siehe
  [Was die Kennzahlen bedeuten](#what-the-figures-mean)).

Auf einem schmalen Bildschirm sind die weniger wichtigen Spalten ausgeblendet. Wählen Sie den Namen einer Session, um
sie zu öffnen.

## Session-Typen {#session-types}

| Typ | Was er ist |
|---|---|
| **Backup** | Ein Lauf eines Backup-Jobs. Backups von Kubernetes-Namespaces erscheinen als „Namespace backup“. |
| **Restore** | Der Restore einer ganzen VM („VM restore“) oder eines Kubernetes-Namespaces oder -Clusters („Namespace restore“). |
| **File restore** | Dateien und Ordner, zurückgeschrieben in eine VM, einen PVC oder auf eine Freigabe. |
| **SQL restore**, **SQL publish**, **SQL export** | Eine SQL-Server-Datenbank, wiederhergestellt, für eine Weile bereitgestellt oder als .bak-Datei exportiert. |
| **SQL Server backups** | Die Log- und Vollbackups eines Jobs an einem Tag. Jeder Lauf des Tages kommt hinzu. |
| **Instant recovery** | Eine VM, die aus einem Restore-Point läuft. |
| **AD explore**, **AD restore** | Eine Active-Directory-Datenbank, zum Durchsuchen geöffnet, und daraus wiederhergestellte Objekte. |
| **Maintenance** | Arbeit am Repository nach Aufbewahrung und Löschungen. |
| **Move between extents** | Ketten von Restore-Points, innerhalb eines Scale-out-Repositorys verschoben. |
| **Backup copy** | Ein Lauf eines Backup-Copy-Jobs. |
| **Backup to tape**, **Restore from tape** | Ein Lauf eines Tape-Jobs und eine von Tape zurückgeholte Kopie. |
| **Tape library** | Eine Library-Aktion: laden, entladen, importieren, exportieren, Inventur, Scan oder Neuaufbau des Katalogs. |

Agenten-Installationen und offene Datei-Browser sind ebenfalls Sessions; sie erscheinen unter **All**.

Eine Session ist **Queued**, **Running** oder **Stopping** und, wenn sie endet, **Succeeded**, **Warning**, **Failed**
oder **Stopped**. **Warning** bedeutet, dass sie fertig wurde, aber etwas einen Blick braucht: Das Log sagt, was.

## Eine Session lesen {#read-a-session}

Der Kopf einer Session nennt ihre Art, wer oder was sie gestartet hat, wann und wie lange sie gedauert hat, mit einer
kurzen Zusammenfassung, wenn sie fertig ist. Darunter:

![Eine Backup-Session: Dauer, Raten, was gelesen und gespeichert wurde, Deduplizierung und Kompression, der Engpass, das Durchsatzdiagramm und der Datenpfad](images/session.png)

- Der Fortschrittsbalken, während die Session läuft.
- Die Kennzahlen der Session. Ein Backup zeigt **Duration**, **Processing rate**, **Processed**, **Read**,
  **Transferred**, **Dedupe**, **Compression** und **Bottleneck**. Ein VM-Restore zeigt **Duration**, **Restore rate**,
  **Restored** und **Transferred**. Ein Verschieben zwischen Extents zeigt **Chains**, **Copied** und **Copy rate**. Eine
  Library-Aktion hat keine Kennzahlen, nur ihr Log.
- **Throughput:** ein Diagramm der Raten über die Laufzeit (siehe [Das Durchsatzdiagramm](#the-throughput-chart)).
- **Processed data:** ein Balken, der das Verarbeitete in unveränderte, leere, schon gespeicherte und neue Daten
  aufteilt.
- **Data path:** welchen Weg die Daten genommen haben (siehe [Der Datenpfad](#the-data-path)).
- **Disks:** jeder Datenträger (oder jedes Volume) mit seinem Modus, Transport, seinen Kennzahlen und seinem Engpass.
  Ein vollständiges Lesen ist mit `*` markiert; zeigen Sie mit der Maus darauf, um den Grund zu sehen, zum Beispiel eine
  zurückgesetzte Änderungsverfolgung.
- **Objects:** jede VM, jeder Computer oder Namespace der Session mit Zustand, Fortschritt und Kennzahlen und, wenn sie
  fehlschlug, ihrem Fehler.
- **Log:** jede Zeile der Session mit ihrer Zeit. Warnungen und Fehler sind hervorgehoben.

Ein Lauf eines Backup- oder Copy-Jobs zeigt in seinem Kopf **Run n of m**: Die Pfeile öffnen den Lauf des Jobs davor
und danach, und **Edit job** öffnet den Job (**Job settings** ohne die Rolle Administrator). Ein Tag der
SQL-Server-Backups eines Jobs zählt Tage auf dieselbe Weise. Aus **Backup Jobs** geöffnet, führt der Zurück-Pfeil
dorthin.

Die Kennzahlen werden mit der Session aufbewahrt. Jeder Datenträger schreibt außerdem eine Zusammenfassungszeile ins
Log.

## Was die Kennzahlen bedeuten {#what-the-figures-mean}

| Kennzahl | Bedeutung |
|---|---|
| **Processed** | Der Teil der Datenträger, der bearbeitet wurde. Er teilt sich in die vier Teile darunter, die zusammen Processed ergeben. |
| Unverändert | Nicht gelesen, weil die Änderungsverfolgung seit dem vorigen Restore-Point keine Änderung meldet. |
| Leer | Daten, die nur aus Nullen bestehen. Sie werden nicht gespeichert. |
| Schon gespeichert | Daten, die schon im Repository waren, aus diesem Backup, einem früheren oder von einer anderen VM. |
| Neu | Neue Daten, vor der Kompression. |
| **Read** | Von der Quelle empfangene Bytes. Mit Änderungsverfolgung nur die geänderten Daten. |
| **Transferred** | Ins Repository geschriebene Bytes, nach der Kompression. |
| **Processing rate** | Processed geteilt durch die Übertragungszeit. Für die ganze Session wird stattdessen ihre Laufzeit verwendet. |
| **Dedupe** | (Schon gespeichert + Neu) ÷ Neu. |
| **Compression** | Neu ÷ Transferred. |
| **Bottleneck** | Die am stärksten ausgelastete Stufe und der Anteil der Zeit, in dem sie ausgelastet war: „source“ ist das Lesen von der Quelle, „processing“ das Hashen und Komprimieren, „target“ das Schreiben ins Repository. |

## Das Durchsatzdiagramm {#the-throughput-chart}

**Throughput** zeigt die Raten der Session über ihre Laufzeit:
- **Read** und **Transferred** bei einem Backup;
- **Restored** und **Sent to the host** bei einem VM-Restore;
- **Copied** bei einem Verschieben zwischen Extents.

Während die Session läuft, wächst das Diagramm alle 10 Sekunden, und sein Kopf zeigt die aktuelle Rate. Danach zeigt es
den Durchschnitt und den Spitzenwert. Zeigen Sie mit der Maus auf das Diagramm, um beide Raten zu einem Zeitpunkt zu
sehen; **As a table** listet jeden Punkt. Eine ruhige Strecke ohne Fortschritt, etwa der Snapshot der nächsten VM, wird
flach auf ihrem Durchschnitt gezeichnet. Eine lange Session wird in breiteren Schritten gezeichnet.

## Der Datenpfad {#the-data-path}

**Data path** zeigt den Weg, den die Daten einer Session genommen haben: die Quellen, die sie gelesen hat, die
Backup-Proxys, den Backup-Server, die Repositories (Verzeichnisse, Extents, S3-Buckets) und Tape-Laufwerke und die
Strecken dazwischen. Jede Strecke nennt ihren Transport, zum Beispiel `hotadd`, `nbd`, `agent`, `mover`, `s3` oder
`tape`.

Wählen Sie eine Ansicht:
- **Collapsed:** jeder Weg als eine Zeile aus Maschinen und Strecken. Ein Balken unter jeder Maschine zeigt, wie
  ausgelastet sie war; die Strecken bewegen sich, während Daten fließen. Zeigen Sie mit der Maus auf eine Maschine oder
  eine Strecke, um ihre Zahlen zu sehen.
- **Stages:** die Maschinen in Spalten von der Quelle zum Ziel, mit einer Tabelle aller Strecken.
- **Networks:** dasselbe, sortiert nach den Netzwerken (IP-Subnetzen), die die Strecken nutzen, mit der
  Netzwerkschnittstelle an jedem Ende. Ein Subnetz, das in einem weiteren derselben Ansicht liegt, zählt als dieses
  Netzwerk: Ein mit 192.0.2.0/24 eingerichteter Server und ein mit 192.0.2.128/25 eingerichteter Proxy teilen sich ein
  Band. Ein Computer zeigt die Netzwerkkarten, die sein Agent gemeldet hat.

Für jede Strecke:
- **Ø since start:** die Bytes, die sie übertragen hat, geteilt durch die Zeit, in der sie Daten übertragen hat. Eine
  Strecke, die eine von sechs VMs bedient hat, wird nicht über die ganze Session gemittelt.
- **Ø last 15 min:** der Durchschnitt der letzten 15 Minuten.
- **Moved:** die Bytes, die sie übertragen hat. Lese-Strecken zählen, was von der Quelle gelesen wurde; die Strecken
  danach zählen, was geschrieben wurde (nach der Kompression gespeichert, von einer Kopie gesendet, auf Tape oder in ein
  Restore-Ziel geschrieben).
- **Busy** und **Link use:** wie ausgelastet die Stufe war und die durchschnittliche Rate im Verhältnis zur
  Verbindungsgeschwindigkeit des langsameren Endes.

Eine Stufe oder eine Verbindung, die 85 % der Zeit oder mehr ausgelastet ist, ist der Engpass. Der Kopf der Karte nennt
ihn oder sagt, dass es keinen Engpass gibt. Metadaten zwischen Proxys und dem Backup-Server (Indizes, Pläne, Status)
werden gezeigt, aber nicht gemessen. Während die Session läuft, werden die Zahlen alle 30 Sekunden aktualisiert. Es gibt
keine Werte pro Sekunde.

Backups (auch aus Storage-Snapshots, von Computern und von Kubernetes-Namespaces), Backup-Kopien, Verschiebungen
zwischen Extents, Tape-Jobs und VM-Restores zeigen ihren Datenpfad. Wenn ein Weg abgelehnt wurde und die Session auf
einen anderen ausgewichen ist, wird nur der Weg gezeigt, den sie genommen hat. Die Ansicht **Networks** braucht die
Netzwerkschnittstellen beider Enden. Eine Strecke innerhalb einer Maschine hat keine: Ein Repository auf der eigenen
Platte eines Proxys steht neben diesem Proxy, in seinem Netz.

Ein Administrator kann die Zahlen unter **Administration → Settings**, Reiter **Sessions**, ausschalten: Schalten Sie
**Recorded** unter **Data path numbers** aus. Sessions, die danach beginnen, zeigen ihren Pfad ohne Zahlen.

## Eine Session stoppen {#stop-a-session}

Solange eine Session wartet oder läuft, beendet **Stop** sie. Die Konsole fragt nicht nach; die Session zeigt
**Stopping**, bis sie fertig aufgeräumt hat, was sie aufräumen muss.

- Backups, Kopien, Wartung und Tape-Jobs brauchen die Rolle Operator.
- Restores jeder Art, Datei-Restores, Instant Recoveries und Active-Directory-Sessions brauchen die Rolle Restore
  operator.
- Mit einer Rolle auf einer Objektgruppe können Sie die Sessions der VMs Ihrer Gruppen stoppen und die, die Sie
  gestartet haben.
- Ein SQL publisher kann die Bereitstellungen und Exporte stoppen, die er gestartet hat. Eine Bereitstellungs-Session
  hat **Unpublish** statt **Stop** (siehe [SQL-Server-Datenbanken bereitstellen](sql-publishing.md)).

Eine Session **SQL Server backups** lässt sich nicht stoppen; sie gehört zum Zeitplan des Jobs.

## Sessions SQL Server backups {#sql-server-backups-sessions}

Eine Session **SQL Server backups** sammelt die Log- und Vollbackups eines Jobs an einem Tag. Sie zeigt:
- **Log backups**, **Full backups**, **Backed up** und, für heute, **RPO now**: das Alter des ältesten letzten
  Log-Backups;
- **Databases**, mit dem Wiederherstellungsmodell, der Log-Kette und den letzten Backups jeder Datenbank
  (**All databases** öffnet die Liste aller Datenbanken);
- **Runs**: jeden Lauf des Tages. Wählen Sie einen Lauf, um seine Zeilen je VM zu sehen.

Ihr Log zeigt die Warnungen und den letzten Lauf. **Show all** zeigt jede Zeile, **Warnings and last run only** geht
zurück. Mit einer Rolle auf einer Objektgruppe sehen Sie die VMs und das Log der Session, aber nicht die Kennzahlen des
Tages.

Wie Log-Backups funktionieren, steht in [SQL-Server-Datenbanken](sql-server.md).
