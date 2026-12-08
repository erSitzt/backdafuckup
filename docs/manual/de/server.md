---
audience: [administrator]
group: administration
order: 80
translated-from: 3e5f976da0d1
---
# Der Backup-Server selbst

Der Backup-Server hält den Katalog von allem, was er sichert, und die Schlüssel zu den Passwörtern, die er speichert.
Dieses Kapitel sagt, was Sie auf dem Server sichern, wie Sie ihn nach einem Verlust zurückholen, wie Sie ihn
aktualisieren und wie Sie ihn auf eine andere Maschine umziehen.

Dieses Kapitel ist für Administratoren mit Zugriff auf das Betriebssystem des Servers und seine PostgreSQL-Datenbank.

## Was der Server wo ablegt {#what-the-server-keeps-where}

| Was | Linux | Windows |
|---|---|---|
| Programm | `/opt/backdafuckup` | `%ProgramFiles%\backdafuckup` |
| Konfiguration (`appsettings.json`) | `/etc/backdafuckup` | `%ProgramData%\backdafuckup` |
| Daten: der [Schlüsselbund](glossary.md#key-ring) (`keys`), das HTTPS-Zertifikat (`server-certificate.pfx`), die Installations-ID (`installation-id`), Caches von S3-Repositories, exportierte SQL-Server-Datenbanken, Daten von Instant Recovery | `/var/lib/backdafuckup` | `%ProgramData%\backdafuckup` |
| Logs | `/var/log/backdafuckup` | `%ProgramData%\backdafuckup\logs` |
| Katalog: Quellen, Jobs, Benutzer, Zugangsdaten, Restore-Points, History, der Tape-Katalog | die PostgreSQL-Datenbank | die PostgreSQL-Datenbank |
| Backup-Daten | die Repositories | die Repositories |

- Der Schlüsselbund verschlüsselt jedes Passwort und jedes Geheimnis, das der Server speichert: von Pools, vCentern und
  Clustern, Zugangsdaten, S3-Schlüssel, Konten von Storage-Systemen, Anmelde-Provider und Tape-Schlüssel. Ohne ihn
  müssen sie alle neu eingegeben werden.
- Das Zertifikat ist das HTTPS-Zertifikat des Servers. Gast-Agenten, Proxys und die anderen Agenten vertrauen genau
  seinem Schlüssel. Der Server erneuert es mit demselben Schlüssel, bevor es abläuft und wenn sich sein Hostname
  ändert.
- Die Installations-ID weist diese Installation gegenüber ihren S3-Repositories aus, die sie mit einer Lease hält.

## Den Server sichern {#back-up-the-server}

Die Repositories enthalten Ihre Backups, und jedes beschreibt sich selbst. Was die Repositories nicht haben, sind der
Katalog und der Schlüsselbund. Sichern Sie:

1. Die Katalogdatenbank, jeden Tag, zum Beispiel mit `pg_dump`:

   ```bash
   sudo -u postgres pg_dump -Fc -f /var/backups/backdafuckup-catalog.dump backdafuckup
   ```

2. Den Schlüsselbund, als Export (siehe [Den Schlüsselbund exportieren](#export-the-key-ring)). Exportieren Sie ihn
   erneut, wenn der Server einen neuen Schlüssel bekommt, etwa alle 90 Tage: **Home** sagt es dann.
3. Das Zertifikat und die Installations-ID: `server-certificate.pfx` und `installation-id` im Datenverzeichnis.
4. Die Konfiguration, `appsettings.json`.

Bewahren Sie die Kopien getrennt vom Server auf. Bewahren Sie die Datei des Schlüsselbunds und ihre Passphrase
getrennt voneinander auf.

## Den Schlüsselbund exportieren {#export-the-key-ring}

Der Schlüsselbund verschlüsselt jedes Passwort und jedes Geheimnis, das der Server speichert. Sein Export ist eine
Datei, die mit einer Passphrase verschlüsselt ist, die Sie wählen. Mit der Datei und der Passphrase liest ein neuer
Server die gespeicherten Geheimnisse, unter Linux und unter Windows.

> [!IMPORTANT]
> Unter Windows ist der Schlüsselbund im Datenverzeichnis mit einem Schlüssel der Windows-Installation selbst
> geschützt: Eine Kopie des Ordners kann nur genau diese Installation lesen, zum Beispiel nachdem Sie die ganze
> Maschine aus einem Image wiederhergestellt haben. Nur der Export bringt den Schlüsselbund auf eine andere Maschine.

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Administration → Settings** und den Reiter **Key ring**.
2. Geben Sie zweimal eine Passphrase mit mindestens 12 Zeichen ein.
3. Wählen Sie **Export**. Das Ableiten des Schlüssels aus der Passphrase dauert einige Sekunden; dann speichert der
   Browser die Datei `backdafuckup-keys-<date>.bdfukeys`.

Der Reiter zeigt, wann und von wem der Schlüsselbund zuletzt exportiert wurde und ob dieser Export noch jeden Schlüssel
enthält. Der Server fügt etwa alle 90 Tage einen neuen Schlüssel hinzu und verschlüsselt die ab dann gespeicherten
Geheimnisse damit. Bis Sie erneut exportieren, listet **Home** unter **Needs attention** „The key ring has a key that
its last export lacks“, und der Schritt **Export the server's key ring** von **Getting started** ist wieder offen.

Auf dem Server-Host schreibt der Befehl `export-keys` dieselbe Datei, zum Beispiel aus einer geplanten Aufgabe. Er
fragt zweimal nach der Passphrase; aus einer Pipe liest er die erste Zeile. Kopieren Sie die Datei danach vom Server
weg.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup export-keys /var/lib/backdafuckup/backdafuckup-keys.bdfukeys
```

Windows, in einer als Administrator gestarteten PowerShell:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" export-keys D:\backup\backdafuckup-keys.bdfukeys
```

Ohne die Passphrase lässt sich die Datei nicht lesen. Jeder Export und Import wird im Audit-Log festgehalten.

## Den Schlüsselbund auf einem neuen Server importieren {#import-the-key-ring-on-a-new-server}

Führen Sie `import-keys` auf dem Host des neuen Servers aus, bevor sein Dienst startet und nachdem seine Konfiguration
(`appsettings.json`) bereitliegt. Der Befehl fragt nach der Passphrase, schreibt die Schlüssel ins Datenverzeichnis und
schützt sie so, wie diese Maschine ihre eigenen Schlüssel schützt. Schlüssel, die schon dort sind, bleiben unverändert.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup import-keys /var/lib/backdafuckup/backdafuckup-keys.bdfukeys
```

Windows, in einer als Administrator gestarteten PowerShell:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" import-keys C:\Temp\backdafuckup-keys.bdfukeys
```

Starten Sie dann den Dienst. Lief er schon, starten Sie ihn neu. Löschen Sie die Datei vom Server, sobald der Dienst
läuft.

Auch die Backups selbst brauchen eine zweite Kopie: einen [Backup-Copy-Job](copy-jobs.md) in ein anderes Repository
oder [Tape](tape.md).

## Den Server nach einem Verlust wiederherstellen {#restore-the-server-after-a-loss}

Mit einem Katalog-Backup und dem Export des Schlüsselbunds: Installieren Sie einen neuen Server und holen Sie beides
zurück, wie in [Den Server auf eine andere Maschine umziehen](#move-the-server-to-another-machine) beschrieben.

Nur mit den Repositories:

1. Installieren Sie einen neuen Backup-Server (siehe [Installation](installation.md)).
2. Fügen Sie jedes Repository unter seinem Pfad oder dem Ordner seines Buckets wieder hinzu (siehe
   [Ein Verzeichnis-Repository hinzufügen](repositories.md#add-a-directory-repository) und
   [S3-Repositories](s3-repositories.md)). Seine Restore-Points werden importiert. Ein S3-Repository lässt sich
   hinzufügen, sobald die Lease des verlorenen Servers älter als zehn Minuten ist; vorher haken Sie nach dem Test
   **Take it over from …** an.
3. Fügen Sie die Extents von Scale-out-Repositories wieder hinzu (siehe [Grenzen](scale-out.md#limits)).
4. Bauen Sie den Tape-Katalog aus den Tapes neu auf (siehe [Tape](tape.md)).
5. Richten Sie Quellen, Zugangsdaten, Proxys, Gast-Agenten, Jobs und Benutzer neu ein.

Mit einem Katalog-Backup, das älter ist als die Repositories: Stellen Sie es wieder her und führen Sie dann auf jedem
Repository
[Im Katalog fehlende Restore-Points importieren](repositories.md#import-restore-points-missing-in-the-catalog) aus, um
die seitdem entstandenen Restore-Points hinzuzufügen.

## Den Server aktualisieren {#update-the-server}

Der Server meldet, wenn eine neue Version veröffentlicht ist: **Version … available** in der oberen Leiste für
Administratoren und **New versions** auf **About** mit den Release Notes (siehe [Updates](settings.md#updates)). Er
installiert nie selbst etwas.

Vor dem Update:
- Stellen Sie sicher, dass keine Session läuft: Sehen Sie unter **Home** auf **Running now** oder unter **History**
  nach. Ein Neustart unterbricht laufende Backups und Restores.
- Migrieren oder stoppen Sie laufende Instant Recoveries, wenn Sie können. Die Datenträger ihrer VMs pausieren,
  während der Dienst neu startet, und laufen danach weiter.
- Sichern Sie den Katalog. Die neue Version aktualisiert die Katalogdatenbank beim ersten Start; um zur alten Version
  zurückzukehren, brauchen Sie dieses Backup.

Unter Linux, mit dem neuen Release in `~/backdafuckup-new`:

```bash
sudo systemctl stop backdafuckup
sudo mv /opt/backdafuckup /opt/backdafuckup.previous
sudo mkdir /opt/backdafuckup && sudo cp -r ~/backdafuckup-new/* /opt/backdafuckup/
sudo systemctl start backdafuckup
```

Die Konfiguration in `/etc/backdafuckup` und die Daten in `/var/lib/backdafuckup` bleiben unverändert. Wenn die
Versionshinweise eine geänderte systemd-Unit nennen, installieren Sie sie, behalten Sie Ihre `ReadWritePaths` und
führen Sie `sudo systemctl daemon-reload` aus.

Unter Windows starten Sie das Setup des neuen Releases als Administrator (siehe
[Unter Windows mit dem Setup installieren](installation.md#install-on-windows-with-the-setup)); es aktualisiert auch
einen Server, der mit `install-service.ps1` installiert wurde. Bevor es den Dienst stoppt, fragt es den laufenden
Server, was ein Neustart unterbrechen würde:
- Laufende, wartende oder stoppende Sessions listet es auf; wählen Sie **Erneut prüfen**, sobald sie beendet sind,
  oder **Abbrechen**.
- Instant Recoveries pausieren nur: Das Setup listet ihre VMs auf und lässt Sie **Trotzdem aktualisieren**.

Das Setup behält die installierte Version in `%ProgramFiles%\backdafuckup.previous`, ersetzt den Programmordner und
wartet bis zu 3 Minuten, bis die neue Version antwortet. Tut sie das nicht, bietet das Setup an, die vorherige Version
zurückzuholen. Die Konfiguration und die Daten in `%ProgramData%\backdafuckup` bleiben unverändert.

Unbeaufsichtigt (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`) aktualisiert das Setup nur, wenn nichts läuft, oder mit
`/FORCE` trotzdem, und holt die vorherige Version selbst zurück, wenn die neue nicht antwortet.

Ohne das Setup, in einer als Administrator gestarteten PowerShell:

1. Stoppen Sie den Dienst: `Stop-Service backdafuckup`.
2. Führen Sie im Ordner mit dem neuen Build `.\install-service.ps1` aus.

Das Skript kopiert das Programm nach `%ProgramFiles%\backdafuckup`, registriert den Dienst neu und startet ihn.

Nach dem Update:
- Beim Start aktualisiert der Server die Katalogdatenbank. Er wartet bis zu drei Minuten darauf, dass die Datenbank
  antwortet.
- **About** zeigt die laufende Version.
- Backup-Proxys und Gast-Agenten aktualisieren sich selbst; die Agenten in Kubernetes-Clustern aktualisiert der Server.
  Tape-Agenten werden von Hand aktualisiert (siehe [Tape](tape.md)).

## Den Server auf eine andere Maschine umziehen {#move-the-server-to-another-machine}

Ziehen Sie auf eine Maschine mit demselben Betriebssystem um und installieren Sie dort dieselbe Version von
backdafuckup.

1. Warten Sie auf dem alten Server, bis keine Session läuft. Stoppen und deaktivieren Sie dann seinen Dienst, damit er
   nicht wieder startet.
2. Sichern Sie den Katalog (siehe [Den Server sichern](#back-up-the-server)), exportieren Sie den Schlüsselbund (siehe
   [Den Schlüsselbund exportieren](#export-the-key-ring)) und kopieren Sie `server-certificate.pfx`, `installation-id`
   und `appsettings.json`.
3. Installieren Sie auf der neuen Maschine PostgreSQL und backdafuckup wie in [Installation](installation.md)
   beschrieben, aber starten Sie den Dienst noch nicht. Unter Windows stoppen Sie ihn nach der Installation.
4. Stellen Sie den Katalog in die neue, leere Datenbank wieder her:

   ```bash
   sudo -u postgres createdb -O backdafuckup backdafuckup
   sudo -u postgres pg_restore -d backdafuckup --no-owner --role=backdafuckup backdafuckup-catalog.dump
   ```

5. Legen Sie die kopierten Dateien in das neue Datenverzeichnis und das Konfigurationsverzeichnis. Prüfen Sie den
   Connection-String in `appsettings.json`. Unter Linux übergeben Sie die Dateien dem Dienstbenutzer:
   `sudo chown -R backdafuckup:backdafuckup /var/lib/backdafuckup`. Importieren Sie dann den Schlüsselbund (siehe
   [Den Schlüsselbund auf einem neuen Server importieren](#import-the-key-ring-on-a-new-server)).
6. Machen Sie die Repositories unter denselben Pfaden wie vorher verfügbar: dieselben Einhängepunkte (in den
   `ReadWritePaths` des Dienstes erlaubt, siehe
   [Ein Volume auf dem Backup-Server vorbereiten](repositories.md#prepare-a-volume-on-the-backup-server)) oder dieselben
   Laufwerksbuchstaben. Die Konsole kann den Pfad eines Repositorys nicht ändern.
7. Geben Sie der neuen Maschine den Hostnamen des alten Servers und, wenn möglich, seine Adresse, oder lassen Sie den
   alten Namen im DNS auf die neue Maschine zeigen. Gast-Agenten, Proxys, Prometheus und Browser erreichen den Server
   unter diesem Namen. Ändert sich der Hostname, stellt der Server sein Zertifikat mit demselben Schlüssel neu aus:
   Agenten und Proxys vertrauen ihm weiter, aber geben Sie Prometheus das neue Zertifikat (siehe
   [Monitoring mit Prometheus](monitoring.md)).
8. Starten Sie den Dienst und melden Sie sich mit Ihrem vorhandenen Konto an.
9. Prüfen Sie, dass **Backup Infrastructure → Repositories** jedes Repository online zeigt und dass **Backup Proxies**
   und **Guest Agents** ihre Maschinen online zeigen.

Ohne einen Export des Schlüsselbunds geben Sie die gespeicherten Passwörter und Geheimnisse nach dem Umzug neu ein.
Unter Windows führen Sie die PostgreSQL-Programme (`pg_dump.exe`, `createdb.exe`, `pg_restore.exe`) aus dem Ordner
`bin` Ihrer PostgreSQL-Installation aus; unter Linux liegen sie im Pfad, wie in den Schritten oben.

> [!WARNING]
> Betreiben Sie nie den alten und den neuen Server gleichzeitig. Zwei Server dürfen nicht in dieselben Repositories
> schreiben.

## Logs {#logs}

- Linux: `/var/log/backdafuckup` und das Journal des Dienstes: `journalctl -u backdafuckup`.
- Windows: `%ProgramData%\backdafuckup\logs`.

Der Server schreibt eine Log-Datei pro Tag und eine neue, wenn eine Datei 50 MB erreicht; er behält die letzten 30.
Das Audit-Log wird ebenfalls dort geschrieben, als JSON-Zeilen, ein Ereignis pro Zeile, für einen Log-Collector. Das
eigene Log jeder Session steht unter **History**.
