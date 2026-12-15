---
audience: [administrator]
group: administration
order: 14
translated-from: 361d9863cfb3
---
# Scale-out-Repositories

Ein [Scale-out-Repository](glossary.md#scale-out-repository) fasst mehrere Verzeichnis-Repositories auf verschiedenen
Volumes zu einem zusammen. Jedes davon ist ein [Extent](glossary.md#extent). Jobs schreiben in das
Scale-out-Repository, und es entscheidet, auf welchen Extent jedes Backup geht. Wenn sich die Volumes füllen, fügen Sie
einen Extent hinzu, statt Jobs auf ein neues Repository umzuziehen.

Dieses Kapitel ist für Administratoren. Sie brauchen für jede Änderung die Rolle Administrator; jeder mit einer
globalen Rolle sieht das Scale-out-Repository und seine Ketten.

## Wie ein Scale-out-Repository Backups ablegt {#how-a-scale-out-repository-places-backups}

- Eine [Kette](glossary.md#chain) besteht aus den Restore-Points eines Jobs von einer VM oder einem
  Kubernetes-Namespace, zusammen mit den SQL-Server-Backups dieser VM. Eine Kette liegt auf einem Extent: Ein
  inkrementelles Backup verwendet die Daten des Restore-Points davor weiter, und Daten werden nur innerhalb eines
  Extents dedupliziert.
- Neue Ketten gehen auf den aktiven Extent mit dem meisten Platz: sein freier Platz, abzüglich dessen, was laufende
  Backups voraussichtlich schreiben, abzüglich des Anteils **Keep free for new chains**. Liegen zwei Extents weniger als
  2 % auseinander, gewinnt der mit weniger laufenden Backups.
- Vorhandene Ketten bleiben auf ihrem Extent, bis Sie sie verschieben oder eine Neuverteilung sie verschiebt.
- Restore-Points behalten ihre Identität, wohin sie auch verschoben werden. Restores, Prüfung, Tape-Jobs und
  Datei-Restores lesen jeden Restore-Point von dem Extent, auf dem er liegt.

Regeln für Extents:
- Alle Extents eines Scale-out-Repositorys haben dieselbe Blockgröße.
- Zwei Extents auf demselben Volume werden abgelehnt; ihr freier Platz würde doppelt zählen.
- Extents sind Verzeichnisse auf dem Backup-Server oder auf Backup-Proxys, beliebig gemischt (zum Beispiel ein Extent
  pro Proxy, jeder auf seiner eigenen LUN). Ein S3-Repository kann kein Extent sein.

## Ein Repository zum Scale-out-Repository machen {#make-a-repository-a-scale-out-repository}

Beginnen Sie mit einem vorhandenen Verzeichnis-Repository. Es wird der erste Extent und behält seine Restore-Points;
seine Jobs schreiben von da an in das Scale-out-Repository.

1. Öffnen Sie **Backup Infrastructure → Repositories**.
2. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Add extent (makes it a scale-out repository)…**.
3. **Name of the scale-out repository:** der Name, den Jobs von nun an zeigen. Das Repository selbst behält seinen
   Namen als Extent.
4. **Name of the new extent:** ein Name für den zweiten Extent.
5. **On:** **this backup server** oder ein Backup-Proxy, der Repositories halten kann.
6. **Path** (oder **Path on the proxy**): ein Verzeichnis auf einem anderen Volume, das kein anderer Extent nutzt. Die
   Repository-Datenträger eines Proxys erscheinen als Chips unter dem Feld.
7. Wählen Sie **Add extent**.

Das Scale-out-Repository erscheint auf der Seite Repositories unter **Scale-out**, mit einem Balken pro Extent.

## Einen Extent hinzufügen {#add-an-extent}

1. Öffnen Sie das Scale-out-Repository: Wählen Sie seinen Namen unter **Scale-out**, oder öffnen Sie sein Menü (**⋮**)
   und wählen Sie **Open: chains, rebalance, settings**.
2. Wählen Sie **Add extent**.
3. **Name**, **On** und **Path** wie oben.
4. Wählen Sie **Add**.

Neue Ketten können sofort auf den neuen Extent gehen. Vorhandene Ketten bleiben, wo sie sind, bis Sie sie verschieben
oder neu verteilen. Enthält das Verzeichnis schon ein Repository mit derselben Blockgröße, wird es als Extent
importiert, mit seinen Restore-Points.

Ein [verschlüsseltes](repositories.md#encryption) Repository ergibt ein verschlüsseltes Scale-out-Repository: Jeder
neue Extent wird mit demselben Schlüssel verschlüsselt, jeder mit einem eigenen, daraus abgeleiteten Schlüssel. Ein
Verzeichnis, das ein Repository mit einem anderen Schlüssel oder ohne Verschlüsselung enthält, wird abgelehnt: Extents
mischen sich nicht.

## Die Scale-out-Seite {#the-scale-out-page}

Die Seite eines Scale-out-Repositorys hat vier Reiter:
- **Contents:** seine Backups nach Job und Objekt, wie bei jedem Repository (siehe
  [Ein Repository öffnen](repositories.md#open-a-repository)); **on …** nennt die Extents, auf denen die Daten eines
  Objekts liegen. Von hier löschen Sie ganze Backups (siehe
  [Backups aus einem Repository löschen](repositories.md#delete-backups-from-a-repository)).
- **Extents:** jeder Extent mit seinem Zustand, freiem Platz, Ketten und Restore-Points sowie seinem Menü (**⋮**).
- **Chains:** jede Kette mit ihrem Job, dem Extent, auf den ihre neuen Daten gehen (und warum), und wie viel von ihr auf
  welchem Extent liegt. Tippen Sie in den Filter, um eine VM, einen Namespace oder einen Job zu finden.
- **Settings:** wohin neue Ketten gehen und die automatische Neuverteilung (siehe [Einstellungen](#settings)).

Die Seite aktualisiert sich alle paar Sekunden von selbst.

## Zustände von Extents {#extent-states}

| Extent | Neue Ketten | Nächstes Backup einer Kette darauf | Restores daraus |
|---|---|---|---|
| Active | ja | ein inkrementelles dort | ja |
| Sealed | nein | ein neues Vollbackup auf einem anderen Extent; die älteren Restore-Points bleiben, bis die Aufbewahrung sie entfernt | ja |
| Evacuating | nein | ein inkrementelles dort, bis seine Kette verschoben ist | ja |
| Maintenance | nein | ein neues Vollbackup auf einem anderen Extent, oder die VM wird übersprungen (siehe [Einstellungen](#settings)) | nein |
| Offline (Verzeichnis nicht erreichbar oder sein Proxy nicht verbunden) | nein | wie bei Maintenance | nein |

SQL-Server-Log-Backups einer VM, deren Kette auf einem Extent in Wartung oder offline liegt, gehen für diesen Lauf auf
einen anderen Extent.

## Einen Extent versiegeln, warten oder räumen {#seal-maintain-or-evacuate-an-extent}

Öffnen Sie im Reiter **Extents** das Menü des Extents (**⋮**).

- **Seal (no new data):** Der Extent nimmt keine neuen Ketten, und seine Ketten beginnen mit ihrem nächsten Backup neu
  auf einem anderen Extent. Nutzen Sie es für ein Volume, das nicht mehr wachsen soll. **Unseal** lässt ihn wieder neue
  Ketten nehmen.
- **Maintenance…:** schließt den Extent für Arbeiten an seinem Volume. Wählen Sie **Start maintenance**. Dort wird
  nichts gelesen oder geschrieben, bis Sie die Wartung beenden; er schließt, sobald die Restores, Dateibrowser und
  Backups, die ihn gerade nutzen, fertig sind. **End maintenance** öffnet ihn wieder.
- **Evacuate (move all chains away)…:** verschiebt jede Kette auf die anderen aktiven Extents mit dem meisten Platz.
  Wählen Sie **Evacuate**. Restore-Points ohne Job (von Tape zurückgeholt oder von gelöschten Jobs) werden einzeln
  verschoben. Wenn der Extent leer ist, bleibt er versiegelt und lässt sich entfernen.
  **Stop evacuating (stays sealed)** stoppt das Räumen.
- **Remove unreferenced data now:** gibt den Platz gelöschter Restore-Points auf diesem Extent sofort frei.

## Einen Extent entfernen {#remove-an-extent}

Nur ein leerer Extent lässt sich entfernen: Räumen Sie ihn zuerst.

1. Öffnen Sie das Menü des Extents (**⋮**) und wählen Sie **Remove extent (only when empty)**.
2. Wählen Sie **Remove**.

Das Verzeichnis bleibt auf seinem Volume. Die Konsole lehnt ab, solange der Extent Restore-Points oder
SQL-Server-Backups enthält, solange Ketten auf ihm platziert sind, solange eine Verschiebung zwischen Extents läuft oder
ihre Kopien noch nicht aufgeräumt sind, und wenn er der letzte Extent seines Scale-out-Repositorys ist.

## Ein Scale-out-Repository entfernen {#remove-a-scale-out-repository}

Das Scale-out-Repository geht mit allen seinen Extents auf einmal. Ihre Restore-Points verlassen die Konsole; die Daten
bleiben auf den Volumes der Extents.

1. Ändern oder löschen Sie die Backup-Jobs und Copy-Jobs, die hineinschreiben.
2. Öffnen Sie das Menü des Scale-out-Repositorys (**⋮**) und wählen Sie **Remove from the console (data is kept)**,
   dann **Remove**.

Die Konsole lehnt ab, solange eine Verschiebung zwischen Extents läuft und solange Dateibrowser auf seinen
Restore-Points offen sind. Das Verzeichnis jedes Extents lässt sich später wieder als eigenes Repository hinzufügen, was
seine Restore-Points importiert.

## Eine Kette verschieben {#move-a-chain}

1. Öffnen Sie den Reiter **Chains**.
2. Öffnen Sie das Menü der Kette (**⋮**) und wählen Sie **Move to** und den Ziel-Extent. Eine Kette, die auf mehreren
   Extents liegt, bietet an, ihren Teil auf einem davon zu verschieben.
3. Wählen Sie **Move**. Die Konsole öffnet die Session; sie erscheint unter **History** als **Move between extents**.

Was geschieht:
1. Messen: Die Verschiebung misst zuerst, was dem Ziel fehlt: jedes Datenstück der Kette, auch was sie mit anderen
   Ketten teilt. Eine Kette mit wenig eigenen neuen Daten kann trotzdem viele GB brauchen. Eine Verschiebung, die das
   Ziel unter **Keep free for new chains** bringen würde, wird mit beiden Zahlen abgelehnt.
2. Kopieren: Die Restore-Points werden kopiert, die ältesten zuerst, während Backups und Restores weiterlaufen. Nur
   Daten, die das Ziel noch nicht hat, werden kopiert, und jedes Stück wird geprüft. Die SQL-Server-Backups der Kette
   folgen.
3. Umschalten: Die Verschiebung wartet auf ein laufendes Backup der Kette (bis zu **Wait for its backup (min)**),
   kopiert, was dieses Backup geschrieben hat, und schaltet alle Restore-Points auf einmal auf das Ziel um. Das nächste
   Backup der Kette ist ein inkrementelles auf dem Ziel.
4. Aufräumen: Die Kopien auf der Quelle werden gelöscht, sobald niemand sie liest. Ein offener Dateibrowser oder eine
   bereitgestellte Datenbank behält ihre Kopie, bis sie geschlossen ist. Der nächste Aufräumlauf gibt dann etwa die
   eigenen Daten der Kette auf der Quelle frei; mit anderen Ketten geteilte Daten bleiben.

Eine unterbrochene Verschiebung (zum Beispiel durch einen Neustart des Dienstes) lässt ihre Kopien für die nächste
Verschiebung der Kette liegen. Nichts geht verloren oder wird doppelt gezählt.

## Die Extents neu verteilen {#rebalance-the-extents}

1. Wählen Sie auf der Scale-out-Seite **Rebalance…**.
2. Lesen Sie den Plan: den freien Platz jedes Extents jetzt und danach und welche Kette von wo nach wo geht, mit ihrer
   Größe.
3. Wählen Sie den Knopf **Move**, der die Zahl der Ketten und ihre Größe nennt. Oder wählen Sie **Close**, um es zu
   lassen.

Eine Neuverteilung verschiebt Ketten vom vollsten aktiven Extent auf den mit dem meisten Platz, bis die Extents
innerhalb der Grenzen liegen. Sie lässt Ketten in Ruhe, die gerade gesichert werden, die kürzlich verschoben wurden
(**Rest after a move (days)**) oder die innerhalb der nächsten Stunde fällig sind.

Damit die Extents von selbst neu verteilt werden, schalten Sie unter **Settings** die automatische Neuverteilung ein.

## Einstellungen {#settings}

Öffnen Sie den Reiter **Settings**, ändern Sie die Werte und wählen Sie **Save**.

| Einstellung | Was sie bewirkt | Voreinstellung |
|---|---|---|
| **Keep free for new chains (%)** | Neue Ketten gehen nur auf Extents, bei denen mindestens dieser Anteil frei ist. Auch Verschiebungen halten ihn frei. | 5 |
| **Chain on an extent in maintenance or offline: new full on another extent** | Was das nächste Backup einer solchen Kette tut. | an |
| **Move chains by itself in the window when an extent runs low or the extents are too unequal** | Automatische Neuverteilung. | aus |
| **Window from (HH:mm)**, **to (HH:mm)** (am nächsten Tag, wenn früher), **Time zone** und die Tage | Wann die automatische Neuverteilung laufen darf. Ein Lauf, der das Ende des Fensters erreicht, pausiert und setzt im nächsten fort. | 22:00 bis 06:00 UTC, jeden Tag |
| **Low free space (%)** | Ein aktiver Extent mit weniger freiem Platz startet eine automatische Neuverteilung. | 10 |
| **Imbalance (% points)** | Wenn sich die Belegung der Extents um mehr Prozentpunkte unterscheidet, startet eine automatische Neuverteilung. | 15 |
| **At most per run (GiB)** | Begrenzt einen Lauf der automatischen Neuverteilung. 0: kein Limit. | 0 |
| **Rest after a move (days)** | Eine verschobene Kette wird vorher nicht erneut verschoben. | 7 |
| **Move at most (MB/s)** | Verhindert, dass Verschiebungen Backups auf denselben Datenträgern bremsen. 0: kein Limit. | 0 |
| **Wait for its backup (min)** | Wie lange das Umschalten einer Verschiebung auf ein laufendes Backup der Kette wartet; danach wartet die Kette auf ihren nächsten Lauf. | 360 |

## Ein Repository auf ein neues Volume umziehen {#move-a-repository-to-a-new-volume}

Mit einem Scale-out-Repository ziehen Sie auch ein Repository auf ein neues Volume um, während seine Jobs weiterlaufen:

1. Machen Sie das Repository zu einem Scale-out-Repository, mit einem Verzeichnis auf dem neuen Volume als neuem Extent
   (siehe [Ein Repository zum Scale-out-Repository machen](#make-a-repository-a-scale-out-repository)).
2. Räumen Sie den alten Extent: sein Menü (**⋮**), **Evacuate (move all chains away)…**.
3. Wenn er leer ist, entfernen Sie ihn: **Remove extent (only when empty)**.

Die Jobs behalten das Scale-out-Repository als Ziel, und die Restore-Points behalten ihre Identität.

## Grenzen {#limits}

- Daten werden innerhalb eines Extents dedupliziert, nicht über Extents hinweg. VMs, die viele Daten teilen, etwa Klone
  einer Vorlage, deduplizieren am besten auf einem Extent.
- Verschiebungen auf einen und von einem Extent auf einem Proxy laufen über den Backup-Server.
- Nachdem die Datenbank des Backup-Servers verloren ging, fügen Sie das Verzeichnis des ersten Extents wieder als
  Repository hinzu (siehe [Ein Verzeichnis-Repository hinzufügen](repositories.md#add-a-directory-repository)). Machen Sie
  es mit dem Verzeichnis des zweiten Extents zu einem Scale-out-Repository und fügen Sie dann die anderen Extents hinzu.
  Jedes Verzeichnis wird mit seinen Restore-Points importiert.
