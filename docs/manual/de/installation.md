---
audience: [administrator]
group: reference
order: 20
translated-from: 17c4062b4dca
---
# Installation

Dieses Kapitel installiert den Backup-Server unter Linux oder Windows und legt den ersten Administrator an. Es richtet
sich an Administratoren.

Unter Windows installiert das Setup eines Releases den Server und, wenn die Maschine keines hat, PostgreSQL für seinen
Katalog: siehe [Unter Windows mit dem Setup installieren](#install-on-windows-with-the-setup). Ohne das Setup hat jedes
Release den Server für Windows auch als ZIP. Unter Linux bauen Sie den Server aus seinem Quellcode. Sie brauchen:

- eine Maschine, die die [Voraussetzungen](requirements.md#the-backup-server) erfüllt;
- PostgreSQL 15 oder neuer, meist auf derselben Maschine;
- zum Bauen: den Quellcode von backdafuckup und das .NET 10 SDK auf der Maschine, auf der Sie den Server bauen. Der
  Server wird eigenständig (self-contained) gebaut, der Backup-Server selbst braucht also kein .NET.

## Unter Windows mit dem Setup installieren {#install-on-windows-with-the-setup}

Jedes Release auf [GitHub](https://github.com/erSitzt/backdafuckup/releases) hat ein Setup für Windows Server 2019 oder
neuer und Windows 10 1809 oder neuer, x64: `backdafuckup-Setup-<version>.exe`. Es installiert den Server als Dienst
und, wenn die Maschine kein PostgreSQL hat, PostgreSQL 17 für den Katalog.

1. Laden Sie das Setup herunter und vergleichen Sie seine Prüfsumme mit der Zeile in `SHA256SUMS.txt` desselben
   Releases:

   ```powershell
   (Get-FileHash .\backdafuckup-Setup-0.3.0.exe -Algorithm SHA256).Hash
   ```

2. Starten Sie es als Administrator.
3. Geben Sie unter **Server** den HTTPS-Port der Konsole und der API ein (9555). Für Instant Recovery geben Sie die
   Adressen der Hosts ein, die den NFS-Datastore des Servers einbinden, durch Kommas getrennt, oder `*` für jede
   Adresse; das Setup legt Firewall-Regeln für die Ports des NFS-Servers an. Lassen Sie das Feld leer, wenn Sie Instant
   Recovery nicht verwenden.
4. **Katalogdatenbank** erscheint nur, wenn die Maschine bereits ein PostgreSQL hat. Geben Sie das Passwort seines
   Superusers `postgres` ein. Das Setup legt die Rolle und die Datenbank `backdafuckup` mit einem eigenen Passwort an
   und behält das Passwort des Superusers nicht.
5. Lassen Sie **Den HTTPS-Port in der Windows-Firewall freigeben** ausgewählt, sofern Sie die Firewall nicht auf
   anderem Weg verwalten.
6. Die Seite vor **Installieren** zeigt den Port, die Katalogdatenbank und die Firewall-Regeln. Wählen Sie
   **Installieren**. Ohne PostgreSQL lädt das Setup PostgreSQL 17 herunter (etwa 330 MB) und installiert es als Dienst
   `postgresql-17`, nur von dieser Maschine aus erreichbar. Das Passwort seines Superusers `postgres` steht in
   `%ProgramData%\backdafuckup\postgres-superuser.txt`. Fehlt der Maschine die Microsoft-Visual-C++-Laufzeit, die
   PostgreSQL braucht, wie einem frischen Windows Server, installiert das Setup auch sie; es bringt Microsofts Installer
   mit.
7. Die letzte Seite zeigt die Adresse der Konsole und wo das Setup-Token liegt. Weiter geht es mit der
   [ersten Anmeldung](#first-sign-in).

Das Setup schreibt `%ProgramData%\backdafuckup\appsettings.json` mit der Verbindung zum Katalog und dem Port. Gibt es
diese Datei schon, behält das Setup sie und installiert kein PostgreSQL: Für einen Katalog auf einem anderen Server
schreiben Sie die Datei, bevor Sie das Setup starten (siehe [Katalogdatenbank](configuration.md#catalog-database)).

**Ohne Internetzugang** laden Sie `postgresql-17.11-1-windows-x64-binaries.zip` auf einer anderen Maschine von
`https://get.enterprisedb.com/postgresql/` herunter und geben die Datei dem Setup mit:
`backdafuckup-Setup-<version>.exe /PGZIP=C:\temp\postgresql-17.11-1-windows-x64-binaries.zip`. Das Setup nimmt nur
genau diese Datei an, erkannt an ihrer Prüfsumme.

**Unbeaufsichtigt**, zum Beispiel aus einer Softwareverteilung:

```powershell
.\backdafuckup-Setup-0.3.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NFSCLIENTS=192.0.2.11,192.0.2.12
```

| Parameter | Bedeutung |
|---|---|
| `/PORT=<port>` | Der HTTPS-Port statt 9555. |
| `/PGZIP=<datei>` | Die vorher heruntergeladene PostgreSQL-ZIP-Datei. |
| `/PGPASSWORDFILE=<datei>` | Eine Datei mit dem Passwort des Superusers `postgres`, wenn die Maschine bereits ein PostgreSQL hat. |
| `/NOFIREWALL` | Keine Firewall-Regel für den HTTPS-Port. |
| `/NFSCLIENTS=<adressen>` | Firewall-Regeln für den NFS-Server von Instant Recovery, von diesen Adressen (`*`: jede). |
| `/FORCE` | Auch aktualisieren, während Sessions laufen; sie werden unterbrochen. |
| `/LOG=<datei>` | Das Protokoll des Setups in dieser Datei statt in `%TEMP%\Setup Log <datum>.txt`. |

**Um den Server zu entfernen**, deinstallieren Sie **backdafuckup** in den Windows-Einstellungen (**Apps**). Das stoppt
und löscht den Dienst und seine Firewall-Regeln und fragt, ob auch `%ProgramData%\backdafuckup` gelöscht werden soll:
die Konfiguration, der Schlüsselbund, das Zertifikat und die Protokolle sowie das Superuser-Passwort eines PostgreSQL,
das das Setup installiert hat. PostgreSQL mit dem Katalog und die Repositories bleiben erhalten. Behalten Sie den
Ordner, wenn Sie den Server vielleicht wieder installieren: Mit dem Schlüsselbund bleiben die gespeicherten Passwörter
lesbar, und das Setup braucht das Superuser-Passwort für das verbliebene PostgreSQL. Zum Aktualisieren siehe [Den Server
aktualisieren](server.md#update-the-server).

## Bevor Sie beginnen: die Katalogdatenbank {#before-you-start-the-catalog-database}

Legen Sie einen Datenbankbenutzer und eine Datenbank für den Katalog an. Der Server legt seine Tabellen beim ersten
Start selbst an.

Unter Linux:

```bash
sudo -u postgres createuser --pwprompt backdafuckup
sudo -u postgres createdb --owner backdafuckup backdafuckup
```

Unter Windows legen Sie dasselbe mit pgAdmin oder `psql` an: eine Login-Rolle `backdafuckup` mit einem Passwort und eine
Datenbank `backdafuckup`, die ihr gehört.

## Unter Linux installieren {#install-on-linux}

1. Bauen Sie den Server, im Ordner des Quellcodes:

   ```bash
   dotnet publish src/Backdafuckup.Server -c Release -r linux-x64 --self-contained -o publish/linux
   ```

2. Legen Sie den Benutzer an, unter dem der Dienst läuft:

   ```bash
   sudo useradd --system --home /var/lib/backdafuckup backdafuckup
   ```

3. Kopieren Sie das Programm:

   ```bash
   sudo mkdir -p /opt/backdafuckup /etc/backdafuckup
   sudo cp -r publish/linux/* /opt/backdafuckup/
   ```

4. Kopieren Sie die Beispielkonfiguration:

   ```bash
   sudo cp deploy/linux/appsettings.example.json /etc/backdafuckup/appsettings.json
   ```

5. Öffnen Sie `/etc/backdafuckup/appsettings.json` und setzen Sie das Passwort der Datenbank im Connection-String (siehe
   [Katalogdatenbank](configuration.md#catalog-database)). Die Datei enthält dieses Passwort, lassen Sie sie also nur
   root und den Dienst lesen:

   ```bash
   sudo chown root:backdafuckup /etc/backdafuckup/appsettings.json
   sudo chmod 640 /etc/backdafuckup/appsettings.json
   ```

6. Kopieren Sie die Service-Unit:

   ```bash
   sudo cp deploy/linux/backdafuckup.service /etc/systemd/system/
   ```

7. Öffnen Sie `/etc/systemd/system/backdafuckup.service` und tragen Sie jedes Verzeichnis, das ein Repository aufnehmen
   wird, in `ReadWritePaths` ein, zum Beispiel `/mnt/backup`. Der Dienst darf nur in seine eigenen Verzeichnisse und in
   diese schreiben. Schreiben Sie ein `-` vor einen Pfad, den es vielleicht noch nicht gibt (`-/mnt/backup`); ohne es
   startet systemd den Dienst nicht, solange der Pfad fehlt.
8. Starten Sie den Dienst:

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now backdafuckup
   ```

9. Lesen Sie das Setup-Token für die [erste Anmeldung](#first-sign-in):

   ```bash
   sudo journalctl -u backdafuckup | grep "setup token"
   ```

Wenn der Server eine Host-Firewall hat, erlauben Sie darin TCP 9555. Die anderen Ports, die Sie vielleicht brauchen,
stehen in [Netzwerk-Ports](requirements.md#network-ports).

Die mitgelieferte Unit lässt den Dienst auch Tape-Laufwerke nutzen (die Gruppe `tape`) und Port 111 für den NFS-Server
von Instant Recovery binden.

## Unter Windows installieren {#install-on-windows}

Ohne das Setup, aus dem ZIP eines Releases oder aus dem Quellcode:

1. Holen Sie den Server auf einem von zwei Wegen:
   - **Aus einem Release:** Laden Sie `backdafuckup-<version>-win-x64.zip` aus dem Release auf
     [GitHub](https://github.com/erSitzt/backdafuckup/releases) herunter und vergleichen Sie seine Prüfsumme mit der
     Zeile in `SHA256SUMS.txt`. Geben Sie das ZIP vor dem Entpacken frei; sonst blockiert Windows das
     Installationsskript darin, weil es aus dem Internet kommt:

     ```powershell
     (Get-FileHash .\backdafuckup-0.4.0-win-x64.zip -Algorithm SHA256).Hash
     Unblock-File .\backdafuckup-0.4.0-win-x64.zip
     Expand-Archive .\backdafuckup-0.4.0-win-x64.zip publish\win
     ```

     Dem ZIP von 0.3.0 fehlt das Installationsskript: Nehmen Sie `deploy\windows\install-service.ps1` aus dem Quellcode
     dieses Releases und kopieren Sie es nach `publish\win`.
   - **Aus dem Quellcode:** Bauen Sie den Server im Ordner des Quellcodes:

     ```powershell
     dotnet publish src/Backdafuckup.Server -c Release -r win-x64 --self-contained -o publish\win
     Copy-Item deploy\windows\install-service.ps1 publish\win\
     ```

2. Wenn Sie ihn auf einer anderen Maschine geholt haben, kopieren Sie den Ordner `publish\win` auf den Backup-Server.
3. Legen Sie auf dem Backup-Server die Konfigurationsdatei `%ProgramData%\backdafuckup\appsettings.json` mit der
   Verbindung zur Katalogdatenbank an (siehe [Katalogdatenbank](configuration.md#catalog-database)):

   ```json
   {
     "ConnectionStrings": {
       "Catalog": "Host=localhost;Database=backdafuckup;Username=backdafuckup;Password=CHANGE-ME"
     }
   }
   ```

4. Starten Sie PowerShell als Administrator und führen Sie das Installationsskript aus dem kopierten Ordner aus:

   ```powershell
   .\publish\win\install-service.ps1
   ```

   Das Skript installiert und startet den Dienst und erlaubt seinen Port, 9555, in der Windows-Firewall. Für einen
   anderen Port (`Server:HttpsPort`) ergänzen Sie `-HttpsPort <port>`; mit `-NoFirewall` lässt es die Firewall, wie sie
   ist.

5. Lesen Sie das Setup-Token für die [erste Anmeldung](#first-sign-in):

   ```powershell
   Get-Content "$env:ProgramData\backdafuckup\setup-token"
   ```

Das Skript kopiert das Programm nach `C:\Program Files\backdafuckup`, legt den Dienst `backdafuckup` an (automatischer
Start, verzögert; Neustart nach einem Fehler) und startet ihn. Der Ordner `%ProgramData%\backdafuckup` enthält die
Konfiguration, den Schlüsselbund, der gespeicherte Passwörter schützt, und die Logs: Geben Sie nur Administratoren
Zugriff darauf.

Für Instant Recovery legt das Skript auch Firewall-Regeln für die Ports des NFS-Servers an, beschränkt auf die Adressen
der Hosts:

```powershell
.\publish\win\install-service.ps1 -InstantRecoveryFirewall -NfsClients 192.0.2.11,192.0.2.12
```

Ohne `-NfsClients` erlauben die Regeln jede Adresse. Der NFS-Server selbst bleibt aus, bis Sie ihn einschalten (siehe
die [Konfigurationsreferenz](configuration.md#instant-recovery-and-its-nfs-server)).

> [!TIP]
> Der Quellcode enthält auch ein Skript, das einen Windows-Backup-Server von einer Linux-Maschine aus installiert oder
> aktualisiert, PostgreSQL inklusive (in `scripts/deploy`, mit eigener README).

## Erste Anmeldung {#first-sign-in}

1. Öffnen Sie `https://<server>:9555` in einem Browser, zum Beispiel `https://backup01.example.com:9555`.
2. Der Browser warnt vor dem selbstsignierten Zertifikat des Servers. Prüfen Sie, dass Sie den richtigen Server erreicht
   haben, und akzeptieren Sie es, oder [verwenden Sie Ihr eigenes Zertifikat](#the-servers-certificate).
3. Die Konsole zeigt **Welcome to backdafuckup**. Geben Sie das **Setup token** ein.
4. Geben Sie den **Administrator user name** ein; vorgeschlagen ist `admin`.
5. Geben Sie ein **Password** ein und dasselbe noch einmal unter **Repeat password**.
6. Wählen Sie **Create administrator**. Sie sind angemeldet.

Das Setup-Token steht im Log des Servers und in der Datei `setup-token` im Datenverzeichnis des Servers
(`/var/lib/backdafuckup` unter Linux, `%ProgramData%\backdafuckup` unter Windows). Es gilt nur, bis der erste
Administrator existiert.

## Das Zertifikat des Servers {#the-servers-certificate}

Der Server erstellt ein selbstsigniertes Zertifikat für seinen Hostnamen, seinen vollqualifizierten Namen, `localhost`
und seine Adressen. Er stellt es kurz vor dem Ablauf und bei einer Änderung des Hostnamens mit demselben Schlüssel neu
aus. Gast-Agenten, Backup-Proxys und Mover-Pods pinnen diesen Schlüssel und vertrauen dem Server deshalb weiter.

Um stattdessen ein Zertifikat Ihrer eigenen Zertifizierungsstelle zu verwenden, siehe
[Webserver, Port und Zertifikat](configuration.md#web-server-port-and-certificate).

## Wenn der Server nicht startet {#when-the-server-does-not-start}

Beim Start wartet der Server bis zu 3 Minuten auf die Katalogdatenbank, zum Beispiel während PostgreSQL beim Booten noch
startet, und protokolliert jeden Versuch mit Host und Port. Ein falsches Passwort oder ein falscher Datenbankname hält
ihn sofort an. Sehen Sie ins Log:

- Linux: `sudo journalctl -u backdafuckup` oder die Dateien in `/var/log/backdafuckup`.
- Windows: die Dateien in `%ProgramData%\backdafuckup\logs`.

Weitere Probleme und ihre Lösungen stehen in [Fehlerbehebung](troubleshooting.md#the-server-and-the-console).

## Nächste Schritte {#next-steps}

1. Folgen Sie [Erste Schritte](getting-started.md): ein Repository, eine Quelle, ein Job, ein erster Restore.
2. Legen Sie Benutzer an oder verbinden Sie Active Directory oder einen Identity Provider:
   [Benutzer, Rollen und Anmeldung](users-and-roles.md).
3. Sichern Sie den Schlüsselbund des Servers: [Der Backup-Server selbst](server.md).
