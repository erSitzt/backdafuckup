---
audience: [administrator]
group: reference
order: 40
translated-from: 1b9486d459c0
---
# Konfigurationsreferenz

Dieses Kapitel listet die Einstellungen, die der Backup-Server beim Start aus seiner Konfigurationsdatei liest. Es
richtet sich an Administratoren. Die meisten Einstellungen haben gute Voreinstellungen: Eine neue Installation braucht
nur die Verbindung zu ihrer Katalogdatenbank. Einstellungen, die Sie in der Konsole ändern (Anmeldung, die
Server-Adresse für Agenten, das Mover-Image), stehen nicht hier; siehe [Einstellungen](settings.md).

## Wo die Konfiguration liegt {#where-the-configuration-lives}

| Server | Datei |
|---|---|
| Linux | `/etc/backdafuckup/appsettings.json` |
| Windows | `%ProgramData%\backdafuckup\appsettings.json` |

Die Datei ist JSON. Ein Schlüssel, der in diesem Kapitel `Engine:MaxConcurrentBackupSessions` geschrieben wird, ist ein
Abschnitt und ein Wert darin:

```json
{
  "Engine": {
    "MaxConcurrentBackupSessions": 2
  }
}
```

- **Starten Sie den Dienst neu** nach einer Änderung; der Server liest die Datei nur beim Start:
  `sudo systemctl restart backdafuckup` unter Linux, `Restart-Service backdafuckup` unter Windows.
- **Zeitdauern** werden `hh:mm:ss` (`00:30:00` sind 30 Minuten) oder `d.hh:mm:ss` (`3.00:00:00` sind drei Tage)
  geschrieben.
- **Größen**, die auf `Bytes` enden, sind in Bytes (`2147483648` sind 2 GiB); Größen, die auf `MiB` enden, sind in MiB.
- **Umgebungsvariablen** mit dem Präfix `BDFU_` überschreiben die Datei. Schreiben Sie den Schlüssel mit zwei
  Unterstrichen statt jedes Doppelpunkts: `BDFU_ConnectionStrings__Catalog`, `BDFU_Engine__MaxConcurrentBackupSessions`.
  So bleibt ein Passwort aus der Datei heraus, zum Beispiel in einem systemd-Drop-in.

Eine minimale Datei, wie die Installation sie schreibt:

```json
{
  "ConnectionStrings": {
    "Catalog": "Host=localhost;Database=backdafuckup;Username=backdafuckup;Password=CHANGE-ME"
  },
  "Server": {
    "HttpsPort": 9555
  },
  "Engine": {
    "MaxConcurrentBackupSessions": 1,
    "MaxConcurrentRestoreSessions": 2,
    "SessionHistoryDays": 180
  },
  "InstantRecovery": {
    "Enabled": false,
    "ListenAddress": "0.0.0.0",
    "PortmapperMode": "Automatic"
  }
}
```

## Katalogdatenbank {#catalog-database}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `ConnectionStrings:Catalog` | keine (Pflicht) | Der PostgreSQL-Connection-String des Katalogs: `Host=…;Port=5432;Database=…;Username=…;Password=…`. |

Beim Start wartet der Server bis zu 3 Minuten auf die Datenbank, zum Beispiel während PostgreSQL beim Booten noch
startet, und protokolliert jeden Versuch mit Host und Port. Ein falsches Passwort oder ein falscher Datenbankname hält
ihn sofort an.

## Webserver, Port und Zertifikat {#web-server-port-and-certificate}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Server:HttpsPort` | `9555` | Der HTTPS-Port der Konsole, der API, der Agenten und der Proxys. |
| `Kestrel:Certificates:Default` | nicht gesetzt | Ihr eigenes Zertifikat auf dem eigenen Port des Servers (`Server:HttpsPort`), statt des selbstsignierten. |
| `Kestrel:Endpoints` | nicht gesetzt | Ihre eigenen Endpunkte und Ihr Zertifikat. Wenn dieser Abschnitt existiert, ersetzt er `Server:HttpsPort` und das eigene Zertifikat des Servers. |

Ohne diese erstellt der Server ein selbstsigniertes Zertifikat für seinen Hostnamen, seinen vollqualifizierten Namen,
`localhost` und seine Adressen und bewahrt es in seinem Datenverzeichnis auf. Er stellt es kurz vor dem Ablauf (nach 5
Jahren) und bei einer Änderung des Hostnamens mit demselben Schlüssel neu aus. Gast-Agenten, Proxys und Mover-Pods
pinnen seinen Schlüssel und vertrauen ihm deshalb weiter.

Um ein Zertifikat Ihrer eigenen Zertifizierungsstelle zu verwenden, nennen Sie es in `Kestrel:Certificates:Default`
(eine PFX-Datei oder eine PEM-Datei mit `KeyPath`). Der Server behält seinen Port:

```json
{
  "Kestrel": {
    "Certificates": {
      "Default": {
        "Path": "/etc/backdafuckup/backup01.example.com.pfx",
        "Password": "…"
      }
    }
  }
}
```

Für andere Adressen oder Ports geben Sie stattdessen vollständige Endpunkte mit dem Zertifikat an:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:9555",
        "Certificate": {
          "Path": "/etc/backdafuckup/backup01.example.com.pfx",
          "Password": "…"
        }
      }
    }
  }
}
```

> [!IMPORTANT]
> Mit Ihrem eigenen Zertifikat prüfen Gast-Agenten es gegen die vertrauenswürdigen Zertifizierungsstellen ihres
> Windows. Mover-Pods in Kubernetes-Clustern enthalten keine internen Zertifizierungsstellen: Setzen Sie
> `Agent:ServerPins` (siehe [Gast-Agenten und Pins](#guest-agents-and-pins)), damit sie dem Server vertrauen.

## Verzeichnisse {#directories}

| Schlüssel | Voreinstellung unter Linux | Voreinstellung unter Windows | Bedeutung |
|---|---|---|---|
| `Paths:ConfigDirectory` | `/etc/backdafuckup` | `%ProgramData%\backdafuckup` | Woher `appsettings.json` gelesen wird. |
| `Paths:DataDirectory` | `/var/lib/backdafuckup` | `%ProgramData%\backdafuckup` | Der Schlüsselbund, das Zertifikat des Servers, das Setup-Token, die Installations-ID, Caches von S3-Repositories, Overlays von Instant Recoveries. |
| `Paths:LogDirectory` | `/var/log/backdafuckup` | `%ProgramData%\backdafuckup\logs` | Das Server-Log und das Audit-Log als JSON-Zeilen. |

`Paths:ConfigDirectory` sagt, wo die Konfigurationsdatei liegt; setzen Sie es also als Umgebungsvariable des Dienstes:
`BDFU_Paths__ConfigDirectory=/srv/backdafuckup/etc` (ohne das Präfix geht es auch). Das Daten- und das Log-Verzeichnis
lassen sich auch in der Konfigurationsdatei setzen. Unter Linux tragen Sie ein geändertes Verzeichnis zusätzlich in
`ReadWritePaths` des Dienstes ein.

## Sessions und Repositories {#sessions-and-repositories}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Engine:MaxConcurrentBackupSessions` | `1` | Läufe von VM- und Kubernetes-Backup-Jobs gleichzeitig. Weitere warten in der Warteschlange. |
| `Engine:MaxConcurrentComputerBackupSessions` | `2` | Läufe von Computer-Jobs gleichzeitig, neben denen der VM-Jobs, damit ein Lauf, der auf Computer wartet, die VM-Jobs nicht aufhält. |
| `Engine:MaxConcurrentRestoreSessions` | `2` | Restores ganzer VMs und Namespaces gleichzeitig. |
| `Engine:MaxConcurrentFileRestoreSessions` | `2` | Restores von Dateien und Ordnern (auf eine Freigabe oder in eine VM) gleichzeitig. |
| `Engine:MaxConcurrentCopySessions` | `2` | Läufe von Backup-Copy-Jobs gleichzeitig. |
| `Engine:SessionHistoryDays` | `180` | Beendete Sessions, die älter sind, werden aus **History** gelöscht. |
| `Engine:CopyMinInterval` | `00:05:00` | Ein Copy-Job, der direkt nach seinen Backup-Jobs läuft, startet höchstens so oft, sodass aus einer Folge von Läufen eine Kopie wird. |
| `Engine:CopyCatchUpInterval` | `01:00:00` | Ein Copy-Job mit offener Arbeit (sein Ziel war offline, eine Kopie schlug fehl) startet nach dieser Zeit erneut. |
| `Engine:CopyResumeHold` | `3.00:00:00` | Das automatische Aufräumen nicht mehr genutzter Daten eines Repositorys wartet so lange darauf, dass unterbrochene Kopien in das Repository fertig werden. |
| `Engine:PackLooseMaxDuration` | `04:00:00` | Ein Repository auf Pack-Dateien umstellen: wie lange ein Lauf packt, bevor er den nächsten einreiht. |
| `Engine:RepackUnusedPercent` | `20` | Das Aufräumen packt eine Pack-Datei neu, sobald mindestens dieser Anteil ihrer Bytes nicht mehr genutzt wird. |
| `Engine:RepackMaxBytesPerRun` | `274877906944` (256 GiB) | Das Aufräumen kopiert je Lauf höchstens so viel aus Pack-Dateien; der Rest wartet auf den nächsten Lauf. |

## XCP-ng und XenServer {#xcp-ng-and-xenserver}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Xen:OneSnapshotPerStorage` | `true` | VMs auf demselben Storage-Repository bekommen ihre Snapshots nacheinander. Das Lesen der Datenträger läuft trotzdem parallel. Gemeinsam auf geteiltem Speicher gestartet, würde jeder Snapshot so lange dauern wie alle zusammen, und ein eingefrorener Gast würde warten. |
| `Xen:MinStorageFreePercent` | `5` | Jeder Speicher einer VM muss so viel freien Platz (in Prozent) haben, bevor die VM ihren Snapshot bekommt; sonst schlägt die VM mit dem Namen und dem freien Platz des Speichers fehl. `0` schaltet die Prüfung aus. |
| `Xen:HttpExportFormat` | `Vhd` | Das Format des HTTP-Exports, der genutzt wird, wenn NBD nicht verfügbar ist. `Vhd` sendet nur die belegten Blöcke. `Raw` sendet jedes Byte des Datenträgers; verwenden Sie es nur, wenn ein Host den VHD-Stream ablehnt. |
| `Xen:HttpImportFormat` | `Vhd` | Das Format, in dem Restores Datenträger hochladen. `Vhd` sendet nur die Blöcke mit Daten. `Raw` sendet jedes Byte; verwenden Sie es nur, wenn ein Host den VHD-Upload ablehnt. |
| `Xen:CbtBitOrder` | nicht gesetzt | Wie der Server die Listen geänderter Blöcke der Hosts Bit für Bit dekodiert (`MostSignificantBitFirst` oder `LeastSignificantBitFirst`). Nicht gesetzt, liest er sie in ganzen Bytes, was für jeden Host richtig ist. |

> [!WARNING]
> Lassen Sie `Xen:CbtBitOrder` ungesetzt. Es spart nur Lesevorgänge bei Chunks kleiner als 512 KiB, und ein falscher
> Wert lässt inkrementelle Backups Änderungen übersehen.

## Gast-Agenten und Pins {#guest-agents-and-pins}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Agent:ServerPins` | der Schlüssel des eigenen Zertifikats des Servers | SHA-256-Hashes des öffentlichen Schlüssels des Server-Zertifikats (hex), als Liste. Gast-Agenten, Proxys, Tape-Agenten und Mover-Pods vertrauen dem Server anhand dieser Hashes. Setzen Sie sie, wenn der Server ein Zertifikat Ihrer eigenen Zertifizierungsstelle verwendet. |
| `Agent:ServerUrl` | nicht gesetzt | Die Adresse, unter der die Gäste den Server erreichen; nur verwendet, solange in der Konsole keine gesetzt ist (**Backup Infrastructure → Guest Agents**, **Settings**). |
| `Agent:MachineAcceptTimeout` | `00:02:00` | Wie lange der Agent eines Computers brauchen darf, um ein Backup anzunehmen. Einer, der es nicht tut, gilt als offline und wird später nachgeholt. |
| `Agent:SqlSnapshotHoldLimit` | `00:02:00` | Mit der Methode SQL-Server-Snapshot: die längste Zeit, die der Agent die Schreibvorgänge der Datenbanken angehalten lässt, während er auf den Snapshot der VM wartet. |
| `Agent:SqlSnapshotLockWait` | `00:30:00` | Wie lange der SQL-Server-Snapshot auf ein laufendes Log- oder Vollbackup der Instanz wartet. |
| `Agent:TransferSilenceLimit` | `00:05:00` | Ein Restore von Dateien in eine VM schlägt fehl, wenn ihr Agent so lange weder herunterlädt noch sich meldet. Was geschrieben wurde, bleibt. |

## Dateien und Ordner {#files-and-folders}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `FileRestore:IdleTimeout` | `00:30:00` | Ein Dateibrowser schließt nach so langer Zeit ohne Nutzung. |
| `FileRestore:MaxMounts` | `4` | Gleichzeitig geöffnete Dateibrowser. |
| `FileRestore:CacheBytes` | `536870912` (512 MiB) | Arbeitsspeicher, den sich die Dateibrowser, Downloads und Restores als Cache teilen. |
| `FileRestore:DownloadLinkLifetime` | `00:01:00` | Ein Download-Link gilt so lange, einmal, für den Benutzer, der ihn angefordert hat. |
| `FileRestore:MaxZipEntries` | `1000000` | Dateien und Ordner in einem ZIP-Download. Stellen Sie größere Auswahlen auf eine Freigabe wieder her. |
| `FileRestore:MaxAgentTransferItems` | `1000000` | Dateien und Ordner in einem Restore in eine VM. |

## SQL-Server-Restores und Bereitstellen {#sql-server-restores-and-publishing}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `SqlRestore:MaxConcurrentPublishes` | `8` | Bereitstellungen und .bak-Exporte gleichzeitig. |
| `SqlRestore:MaxConcurrentRestores` | `4` | Datenbank-Restores gleichzeitig. |
| `SqlRestore:MaxOverlayBytes` | `21474836480` (20 GiB) | Wie viel eine bereitgestellte Datenbank in ihrer VM schreiben darf; der Agent senkt den Wert, sodass 1 GiB auf diesem Volume frei bleibt. |
| `SqlRestore:LeftoverWaitLimit` | `00:20:00` | Nach einem Neustart des Agenten: wie lange eine Session darauf wartet, dass der Agent zurückkommt, um die Dateien zu löschen, die ein Restore geschrieben hatte. |
| `SqlRestore:CleanupStartDelay` | `00:05:00` | Nach einem Neustart des Servers: wann der Server beginnt, Restores zu prüfen, die der Neustart unterbrochen hat. |
| `SqlRestore:CleanupGiveUpAfter` | `1.00:00:00` | Wie lange nach dem Neustart er sie weiter prüft. |

## Active Directory durchsuchen {#active-directory-explore}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `AdExplore:IdleTimeout` | `01:00:00` | Ein geöffnetes Verzeichnis-Backup, das so lange niemand nutzt, wird geschlossen, und seine Kopie auf dem Domain Controller wird gelöscht. |
| `AdExplore:MaxOpen` | `4` | Gleichzeitig geöffnete Verzeichnis-Backups. |

## Instant Recovery und sein NFS-Server {#instant-recovery-and-its-nfs-server}

Instant Recovery startet VMs direkt aus einem Restore-Point; der Backup-Server stellt den Hosts ihre Datenträger über
NFS 3 bereit. Der NFS-Server ist **aus**, bis Sie ihn hier einschalten. Lesen Sie vorher die Voraussetzungen in
[Voraussetzungen und Netzwerk-Ports](requirements.md#instant-recovery) und [Instant Recovery](instant-recovery.md).

```json
{
  "InstantRecovery": {
    "Enabled": true,
    "ListenAddress": "0.0.0.0",
    "PortmapperMode": "Automatic"
  }
}
```

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `InstantRecovery:Enabled` | `false` | Öffnet die NFS-Ports. |
| `InstantRecovery:ListenAddress` | `0.0.0.0` | Eine Adresse des Backup-Servers, die die Hosts erreichen, oder alle. Jeder Export nimmt nur die Adressen des Hosts an, für den er angelegt wurde. |
| `InstantRecovery:AdvertiseAddress` | nicht gesetzt | Die Adresse, von der die Hosts den Datastore einhängen. Leer: die Listen-Adresse, wenn sie eine einzelne Adresse ist, sonst die Adresse des Servers, die zum Host routet. Setzen Sie sie, wenn die Hosts den Server über NAT oder einen Namen erreichen. |
| `InstantRecovery:PortmapperMode` | `Automatic` | `Own`: Der Server beantwortet den Portmapper auf Port 111 selbst. `System` (Linux): Er registriert seine Ports beim rpcbind der Maschine. `Automatic`: sein eigener, oder rpcbind unter Linux, wenn Port 111 belegt ist oder nicht gebunden werden darf. |
| `InstantRecovery:PortmapperPort` | `111` | Der Portmapper-Port. ESXi erwartet 111. |
| `InstantRecovery:NfsPort` | `2049` | Der NFS-Port. ESXi erwartet 2049. |
| `InstantRecovery:MountPort` | `20048` | Der Port des MOUNT-Protokolls. |
| `InstantRecovery:OverlayDirectory` | `instant-recovery` im Datenverzeichnis | Alles, was die wiederhergestellten VMs schreiben. Legen Sie es auf ein Volume mit Platz dafür. |
| `InstantRecovery:FreeSpaceReserveBytes` | `10737418240` (10 GiB) | Bleibt auf dem Volume des Overlays frei; darüber hinaus schlagen die Schreibvorgänge der VMs mit "no space" fehl. |
| `InstantRecovery:CacheBytes` | `2147483648` (2 GiB) | Datenträgerdaten der Restore-Points, die im Arbeitsspeicher gehalten werden, für alle laufenden Instant Recoveries zusammen. |
| `InstantRecovery:MaxConcurrentSessions` | `4` | Instant Recoveries gleichzeitig (je ein Datastore). |
| `InstantRecovery:MaxVmsPerSession` | `8` | VMs in einer Instant Recovery. |
| `InstantRecovery:AgeWarning` | `1.00:00:00` | Eine laufende Instant Recovery warnt, sobald sie älter ist. Migrieren oder beenden Sie sie. |
| `InstantRecovery:WatchInterval` | `00:00:10` | Wie oft eine laufende Instant Recovery nach ihren VMs sieht (migriert oder von Hand entfernt). |

- **Linux:** Port 111 zu binden braucht die Capability, die die mitgelieferte systemd-Unit gewährt. Der NFS-Server des
  Kernels (`nfs-server`) darf nicht laufen: Er belegt Port 2049.
- **Windows:** Die Windows-Rolle *Server for NFS* belegt die Ports 111 und 2049 und darf nicht installiert sein. Das
  Installationsskript legt Firewall-Regeln für die Ports an, wenn Sie es mit `-InstantRecoveryFirewall` ausführen (siehe
  [Installation](installation.md#install-on-windows)).
- **Wenn ein Port nicht gebunden werden kann**, startet der Server trotzdem. Sein Log nennt den Port und das Programm,
  das ihn belegt.

## Tape {#tape}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Tape:MailSlotPoll` | `00:00:30` | Wie oft in die Mail-Slots nach Kassetten gesehen wird, die ein Operator eingelegt hat. `00:00:00` schaltet es aus. |
| `Tape:LoadTimeout` | `02:30:00` | Wie lange ein Ladevorgang auf das Laufwerk warten darf (eine neue Kassette wird unter Umständen bis zu 2 Stunden kalibriert). |
| `Tape:ReadyPoll` | `00:00:02` | Wie oft ein ladendes Laufwerk gefragt wird, ob es bereit ist. |
| `Tape:OperatorPoll` | `00:00:10` | Wie oft eine Session, die auf eine Kassette in einem einzelnen Laufwerk wartet, das Laufwerk fragt. |
| `Tape:OperatorTimeout` | `12:00:00` | Wie lange eine solche Session wartet, bevor sie fehlschlägt. |
| `Tape:CacheDirectory` | `tape/cache` im Datenverzeichnis | Wo ein VM-Restore direkt vom Tape die gelesenen Chunks ablegt. |
| `Tape:ReserveMiB` | `128` | Wird vor dem Ende eines Tapes freigehalten (mindestens; 0,25 % einer größeren Kassette). |
| `Tape:PipelineMiB` | `32` | Wie viel ein Laufwerk hinter einem Tape-Agenten oder Proxy gleichzeitig unterwegs hält. `0` sendet jeden Befehl einzeln. |

## Anmeldung und API-Tokens {#sign-in-and-api-tokens}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Auth:LoginsPerMinutePerAddress` | `30` | Anmeldeanfragen pro Minute von einer Client-Adresse. Weitere bekommen "too many requests". |
| `Auth:ExternalTokenIdleDays` | `30` | API-Tokens von Benutzern aus Active Directory und von einem Identity Provider funktionieren nicht mehr, wenn sich ihr Benutzer so viele Tage nicht an der Konsole angemeldet hat. Nach einer Anmeldung funktionieren sie wieder. |

## Audit-Log {#audit-log}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Audit:RetentionDays` | `365` | Audit-Ereignisse, die älter sind, werden zweimal am Tag gelöscht. |

## Metriken {#metrics}

| Schlüssel | Voreinstellung | Bedeutung |
|---|---|---|
| `Metrics:Enabled` | `true` | Stellt Prometheus-Metriken unter `/metrics` bereit. `false` entfernt den Endpunkt. |
| `Metrics:CatalogInterval` | `00:01:00` | Wie oft der Zustand von VMs, Repositories, Agenten und SQL-Server-Log-Backups für die Metriken gelesen wird. |
| `Metrics:PoolInterval` | `00:05:00` | Wie oft die Speicher und Snapshots jedes Pools für die Metriken gelesen werden. |
| `Metrics:AgentOfflineAfter` | `00:10:00` | Ein Gast-Agent ohne Kontakt über diese Zeit hinaus gilt in den Metriken als offline. |

Siehe [Monitoring mit Prometheus](monitoring.md).
