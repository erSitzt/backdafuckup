---
audience: [everyone]
group: back-up
order: 60
translated-from: e9028d55954a
---
# Home und die Statuswand

**Home** ist die erste Seite der Konsole. Sie zeigt, was Aufmerksamkeit braucht, was jetzt und als Nächstes läuft und
wie voll die Repositories sind. Jeder Benutzer mit einer globalen Rolle sieht sie, ab Read-only aufwärts. Ein Benutzer
mit Rollen nur auf Objektgruppen beginnt stattdessen bei **Backups & Restore** und ein SQL publisher bei **SQL Server**.

## Die Startseite {#the-home-screen}

Die Zeile unter dem Titel fasst die letzten 24 Stunden zusammen und nennt den nächsten Lauf. Die Seite aktualisiert sich
selbst, wenn sich eine Session ändert, und einmal pro Minute.

![Die Startseite: die letzten 24 Stunden, was Aufmerksamkeit braucht, die Läufe von heute und heute Nacht, die nächsten Jobs und der Platz der Repositories](images/home.png)

- **Customize** wählt das Layout, die Dichte und die Karten, siehe [Home anpassen](#customize-home).
- **Run a job** öffnet **Backup Jobs**, wo Operatoren Jobs starten.
- **Full screen** öffnet die [Statuswand](#the-status-wall). Der Knopf ist da, wenn Ihr Layout **Status wall** ist.

Die meisten Einträge auf den Karten führen zu der Seite, auf der Sie handeln können. Wählen Sie eine Session, um ihr Log
zu öffnen; der Link oben auf einer Karte, etwa **History** oder **Manage**, öffnet die Seite dahinter.

## Karten {#cards}

Diese Karten erscheinen, bis Sie andere wählen:

- **Key figures:**
  - **Last 24 hours:** die in den letzten 24 Stunden gesicherten VMs nach ihrem letzten Ergebnis: ok, Warnung,
    fehlgeschlagen, läuft.
  - **Protected VMs:** die VMs, die einen Restore-Point haben, von allen VMs. **show** öffnet **Inventory** für die ohne
    einen.
  - **Restore point under 24 h:** der Anteil der geschützten VMs, deren neuester Restore-Point jünger als 24 Stunden
    ist, und die VM mit dem ältesten.
  - **Repository space:** wie voll alle Repositories zusammen sind und das vollste mit seinen verbleibenden Tagen.
  - **Infrastructure:** wie viel davon online ist und was ausgefallen ist.
- **Needs attention:** Fehler und Warnungen, siehe [Needs attention](#needs-attention).
- **Running now:** die laufenden Sessions mit ihrem Fortschritt, wie viele VMs oder Namespaces fertig sind und woran
  sie gerade arbeiten; Instant Recoveries mit dem Host, auf dem sie laufen.
- **Today and tonight:** eine Zeitleiste von vor 10 Stunden bis 14 Stunden voraus, eine Spur je Job: was gelaufen ist
  (fertig, Warnung, fehlgeschlagen), was läuft und was geplant ist.
- **Next 24 hours:** Backup- und Tape-Jobs, SQL-Server-Voll- und Systembackups, Log-Backups als eine Zeile und die
  Fenster für die Neuverteilung von Scale-out-Repositories. Jeder Eintrag kommt mit einer geschätzten Dauer: dem Median
  der letzten fünf vollständigen, erfolgreichen Läufe des Jobs. Die Wartung läuft nach Aufbewahrung und Löschungen, hat
  also keinen eigenen Plan.
- **Repositories:** der Platz jedes Repositorys, sein Wachstum pro Woche und seine verbleibenden Tage. Der Server
  zeichnet den Platz jedes Repositorys einmal pro Stunde auf. Das Wachstum vergleicht heute mit vor einer Woche oder,
  solange der Verlauf kürzer ist, mit dem ältesten Tag. Verbleibende Tage werden gezeigt, solange ein Repository wächst.
- **Infrastructure:** Verbindungen, Backup-Proxys, Storage-Systeme, Tape-Libraries und Gast-Agenten, jeweils mit dem,
  was ausgefallen ist.
- **Recent sessions:** die letzten Sessions mit ihrem Ergebnis, ihrer Dauer und ihren Daten.
- **Quick actions:** **Restore a VM**, **Restore files**, **Instant recovery**, **SQL database**, **New backup job** und
  **Run a job**. Jede braucht die Rolle der Aktion, zu der sie führt.

Diese Karten können Sie hinzufügen:

- **Restore point age:** die VMs nach dem Alter ihres neuesten Restore-Points und die ältesten fünf.
- **Instant recoveries:** die VMs, die gerade aus einem Backup laufen, und wie voll ihr Platz für Änderungen ist.
- **Storage snapshots:** die Storage-Systeme und ihre Reader.
- **Tape:** die Libraries, verwendbare Tapes, Aufforderungen für eine Kassette und die nächste Tape-Kopie.
- **SQL Server:** je Server der letzte Lauf, das nächste Log-Backup und das nächste Vollbackup.

## Needs attention {#needs-attention}

**Needs attention** listet zuerst Fehler, dann Warnungen, dann Hinweise. Jeder Eintrag führt zu der Seite, auf der Sie
handeln können. Die Karte zeigt:

- VMs, deren letztes Backup in den letzten 24 Stunden fehlschlug. **Retry** startet den Job erneut nur für diese VM
  (Rolle Operator);
- VMs, die ihr Backup versäumt haben, und VMs in Jobs, die noch keinen Restore-Point haben;
- Repositories, die offline sind oder weniger als 15 % frei oder weniger als 14 Tage übrig haben;
- Verbindungen und Storage-Systeme, die nicht erreichbar sind; Backup-Proxys, Gast-Agenten und Extents, die offline
  sind; Gast-Agenten, die auf ein Update warten;
- Reader von Storage-Snapshots, die ausgeschaltet oder im Prüfmodus sind;
- Tape-Libraries mit einem Fehler, Aufforderungen für eine Kassette und Media-Pools ohne verwendbares Tape;
- Instant Recoveries, deren Platz für Änderungen fast voll ist oder die länger als einen Tag laufen;
- SQL-Server-Log-Backups, die verspätet sind.

Wenn alles in Ordnung ist, sagt die Karte **Nothing needs attention.** Sie zeigt bis zu 8 Einträge und sagt, wie viele
es noch gibt; **History** öffnet die Liste der Sessions.

## Layouts {#layouts}

- **Overview** (die Voreinstellung): die Karten in einem Raster.
- **Timeline:** die Zeitleiste oben, als Plan. **Tonight** zeigt 18:00 bis 08:00, wobei der letzte Lauf jedes Jobs als
  Schatten unter seinem nächsten Plan gezeichnet ist; **Today** zeigt den ganzen Tag; **Week** die Backup-Läufe jedes
  Tages. Daneben: **Up next**, wann die geplante Arbeit endet (**Planned work ends**) und was **Needs attention**.
- **Status wall:** dunkel und groß, für einen Bildschirm. Siehe [Die Statuswand](#the-status-wall).
- **Compact list:** eine Zeile je Karte mit ihrer Kennzahl. Wählen Sie eine Zeile, um die Karte an Ort und Stelle zu
  öffnen.

**Density** (**Comfortable** oder **Compact**) ändert den Abstand zwischen den Karten.

## Home anpassen {#customize-home}

1. Wählen Sie auf **Home** **Customize**.
2. Wählen Sie unter **Layout** **Overview**, **Timeline**, **Status wall** oder **Compact list**.
3. Wählen Sie unter **Density** **Comfortable** oder **Compact**.
4. Haken Sie unter **Cards** die Karten an, die Sie möchten. Verschieben Sie eine Karte mit ihren Pfeilen nach oben
   oder unten. Die Vorschau links zeigt das Ergebnis.
5. Administratoren wählen unter **Save for**: **Only me** oder **Default for everyone** (für jeden Benutzer, der kein
   eigenes Layout hat).
6. Wählen Sie **Save**.

Ihr Layout wird für Ihren Benutzer gespeichert und folgt Ihnen auf jedes Gerät. **Use the default** vergisst Ihr
eigenes Layout, und Sie bekommen wieder die Voreinstellung. Vor dem Speichern kehrt **Undo changes** zu dem Layout
zurück, das Sie haben.

## Die Statuswand {#the-status-wall}

Die Statuswand ist für einen Bildschirm im Büro: dunkel, groß und ohne Klick aus der Entfernung lesbar. Sie zeigt das
Datum und die Uhrzeit, ein Banner, das **All good** sagt oder was Aufmerksamkeit braucht, und Kacheln für das, was jetzt
läuft, was als Nächstes kommt, die letzten 24 Stunden, die Repositories, die Infrastruktur, die Restore-Points unter 24
Stunden und den Plan für heute Nacht. Sie zeigt diese immer, egal welche Karten Sie gewählt haben. Sie aktualisiert sich
alle 30 Sekunden selbst und wenn sich eine Session ändert.

![Die Statuswand: eine dunkle Ansicht mit großer Schrift, die denselben Stand für einen Bildschirm im Büro zeigt](images/wall.png)

Einen Bildschirm einrichten:

1. Melden Sie sich im Browser des Bildschirms mit einem Benutzer an, der eine globale Rolle hat. Ein Read-only-Benutzer
   genügt.
2. Öffnen Sie die Adresse der Statuswand, zum Beispiel `https://backup01.example.com:9555/wall`. Auf **Home** mit dem
   Layout **Status wall** öffnet **Full screen** sie ebenfalls.
3. Schalten Sie den Browser in den Vollbildmodus.

**Back to Home** in der Ecke führt zurück zur Konsole.
