---
audience: [administrator]
group: administration
order: 12
translated-from: 6deb3ea7d202
---
# S3-Repositories

Ein Repository kann ein Ordner eines Buckets auf S3-kompatiblem Objektspeicher sein: AWS S3, ein Anbieter im Internet
(Hetzner, IONOS, Wasabi, Backblaze B2 und andere) als zweiter Brandabschnitt oder ein eigener Dienst (RustFS, Ceph, der
S3-Dienst eines NAS). Es ist ein vollwertiges [Repository](glossary.md#repository): Backup-Jobs schreiben hinein,
Copy-Jobs kopieren hinein und heraus, und Restores, Prüfung, Aufräumläufe und Tape-Jobs lesen direkt daraus.

Dieses Kapitel ist für Administratoren. Sie brauchen die Rolle Administrator, einen Bucket und einen Zugriffsschlüssel
dafür.

> [!WARNING]
> Wählen Sie einen Schlüssel unter **Encryption**, wenn Sie das Repository hinzufügen: Dann sieht der Anbieter nur die
> Größen und die Zahl seiner Objekte (siehe [Verschlüsselung](repositories.md#encryption)). Ohne Verschlüsselung liegen
> die Daten so im Bucket, wie sie sind, und nur TLS schützt sie auf dem Weg; die Konsole markiert ein solches
> Repository als **unencrypted at the provider**.

## Bevor Sie beginnen {#before-you-start}

- Der Bucket existiert. backdafuckup legt nie einen Bucket an und löscht nie einen. Es arbeitet nur unterhalb des
  Ordners, den Sie ihm geben. Ein Ordner, der andere Objekte enthält, wird abgelehnt; verwenden Sie einen leeren Ordner
  oder den Ordner eines vorhandenen backdafuckup-Repositorys.
- Der Zugriffsschlüssel darf in diesem Ordner Objekte auflisten, lesen, schreiben und löschen sowie Multipart-Uploads
  auflisten und abbrechen. Darf er sie nicht auflisten, bleiben Uploads, die ein Fehler abgebrochen hat, im Bucket, und
  das Log der Wartung des Repositorys sagt das; eine Lifecycle-Regel des Buckets, die unvollständige Multipart-Uploads
  abbricht, entfernt sie dann.
- Der Endpunkt ist vom Backup-Server oder von dem Backup-Proxy, der das Repository hält, über HTTPS erreichbar. Sein
  Zertifikat wird von den Zertifizierungsstellen des Systems als vertrauenswürdig anerkannt, oder Sie pinnen seinen
  Schlüssel (ein Dienst mit eigenem Zertifikat).
- Lokaler Platz für einen Cache. Der Server (oder der Proxy) hält einen Cache des Index und der Metadaten des
  Repositorys auf seinem eigenen Datenträger: etwa 32 Byte pro MiB jedes Datenträgers jedes Restore-Points. Alles darin
  lässt sich aus dem Bucket neu aufbauen.
- Die Mindestspeicherdauer des Anbieters, falls er eine berechnet (zum Beispiel 90 Tage): Sie geben sie beim Anlegen des
  Repositorys ein, damit backdafuckup Daten nicht früher neu schreibt.
- Für [unveränderliche Restore-Points](#object-lock): ein Bucket, der mit S3 Object Lock angelegt wurde. Object Lock
  lässt sich nur beim Anlegen eines Buckets einschalten.

## Einstellungen für gängige Anbieter {#settings-for-common-providers}

| Dienst | Endpunkt | Bucket in the path | Checksums only where S3 requires them | Hinweise |
|---|---|---|---|---|
| AWS S3 | `https://s3.<region>.amazonaws.com` | aus oder an | aus oder an | |
| RustFS, Ceph und andere eigene Dienste | die HTTPS-Adresse des Dienstes | an | an | Mit eigenem Zertifikat: Pinnen Sie seinen Schlüssel. |
| Hetzner, IONOS, Wasabi, Backblaze B2 | der regionale Endpunkt des Anbieters | an | an | Mindestspeicherdauer: siehe Anbieter (Wasabi: 90 Tage). |

Dienste ohne Regionen akzeptieren jede Region; behalten Sie `us-east-1`.

## Ein S3-Repository hinzufügen {#add-an-s3-repository}

1. Öffnen Sie **Backup Infrastructure → Repositories** und wählen Sie **Add repository**.
2. Wählen Sie **S3-compatible object storage**.
3. **Name:** ein Name für das Repository.
4. **On:** **this backup server** spricht mit dem Bucket. Oder wählen Sie einen Backup-Proxy, zum Beispiel einen in
   einer DMZ mit Internetzugang, wenn der Backup-Server keinen hat. Nur Proxys, die S3-Repositories halten können,
   stehen in der Liste. Der Proxy bekommt die Schlüssel vom Server über seine verschlüsselte Verbindung und hält sie
   nur im Arbeitsspeicher.
5. **Endpoint (https)**, **Region**, **Bucket** und **Folder in the bucket**, zum Beispiel `backups/site1`.
6. **Access key** und **Secret key**. Das Geheimnis wird verschlüsselt gespeichert und nie wieder angezeigt.
7. **Bucket in the path** und **Checksums only where S3 requires them**: Stellen Sie sie wie in der Tabelle oben ein.
   Beide sind standardmäßig an.
8. **Space it may use (GiB)**: ein Kontingent. Die Konsole zeigt den freien Platz daran gemessen, und die Metriken
   verwenden es. Ohne Kontingent zeigt die Konsole „no limit“.
9. **Repack packs only after (days)**: die Mindestspeicherdauer des Anbieters oder 0.
10. **Repack a pack from (% unused)**: ab welchem Anteil ungenutzter Daten eine teilweise genutzte Pack-Datei neu
    geschrieben wird (20 bis 100, Voreinstellung 50). Jedes Neuschreiben lädt die Daten erneut herunter und hoch.
11. Stellen Sie **Block size**, **Compression level** und **Pack file size** ein wie für ein Verzeichnis (siehe
    [Blockgröße, Kompression und Pack-Größe](repositories.md#block-size-compression-and-pack-size)).
12. **Encryption:** ein Schlüssel der [Schlüsselliste](keys.md). Das Formular wählt den ersten Schlüssel; **None** legt
    die Daten unverschlüsselt beim Anbieter ab.
13. **Immutable restore points (S3 Object Lock):** optional, siehe [Unveränderliche Restore-Points](#object-lock).
    Wählen Sie **Lock mode** und **Immutable for (days)**. Für den Compliance-Modus haken Sie die Bestätigung an.
14. Wählen Sie **Test** und lesen Sie das Ergebnis (siehe unten).
15. Wählen Sie **Add**.

Wenn ein Proxy das Repository hält, läuft **Test** trotzdem vom Backup-Server aus. Erreicht der Server den Endpunkt
nicht, schlägt der Test fehl; legen Sie das Repository trotzdem an: Der Proxy prüft den Bucket erneut, wenn er das
Repository anlegt oder öffnet.

### Was der Test findet {#what-the-test-finds}

**Test** liest das Zertifikat des Endpunkts und sieht in den Ordner:

| Ergebnis | Was geschieht |
|---|---|
| Der Ordner ist leer | Dort wird ein neues Repository angelegt. |
| Der Ordner enthält ein Repository | Es wird hinzugefügt, und seine Restore-Points werden importiert. |
| Der Ordner enthält andere Objekte | Er wird abgelehnt. Wählen Sie einen anderen Ordner. |
| Der Ordner enthält ein angegriffenes Repository | Seine `repo.json` wurde gelöscht oder überschrieben, während eine frühere Version erhalten ist. Dort wird nichts angelegt oder hinzugefügt: [setzen Sie das Repository zurück](#roll-back). |
| Das Zertifikat ist nicht vertrauenswürdig | Prüfen Sie das Zertifikat, das das Ergebnis zeigt, und wählen Sie dann **Pin this key**. Das schaltet **Trust a pinned certificate key** ein und füllt **SHA-256 of the certificate's public key** aus. |
| Eine andere Installation verwendet das Repository | Haken Sie **Take it over from …** nur an, wenn diese Installation es nicht mehr verwendet. |
| S3 Object Lock | Eine Zeile zeigt, ob der Bucket Object Lock und Versionierung hat, seine Standard-Aufbewahrung und wie weit die Uhren von Server und Dienst auseinanderliegen. Mit **Immutable restore points** sagt das Ergebnis außerdem, warum sie in diesem Bucket nicht möglich sind. |
| Der Endpunkt ist nicht erreichbar, oder der Zugriff wird verweigert | Die Meldung nennt die Ursache: Adresse, Zertifikat oder Schlüssel. |

Jede backdafuckup-Installation erneuert jede Minute eine Lease auf ihre S3-Repositories. Ein Repository, dessen Lease
jünger als zehn Minuten ist, wird abgelehnt, außer Sie übernehmen es bewusst. Zwei Installationen dürfen nie in
dasselbe Repository schreiben.

## Unveränderliche Restore-Points (S3 Object Lock) {#object-lock}

Mit S3 Object Lock kann niemand einen Restore-Point für eine Anzahl von Tagen nach seinem Anlegen löschen oder
überschreiben: keine Ransomware, niemand mit dem Zugriffsschlüssel des Repositorys und im Compliance-Modus auch nicht die
Administratoren des Anbieters. Sie wählen es beim Hinzufügen des Repositorys; später lässt es sich weder ein- noch
ausschalten noch ändern.

**Den Bucket vorbereiten:**

- Legen Sie beim Anbieter einen neuen Bucket mit **Object Lock** an. Object Lock schaltet auch die Versionierung ein.
- Setzen Sie **keine Standard-Aufbewahrung** (default retention) für den Bucket. backdafuckup sperrt selbst, was es
  schreibt; der Bucket-Test lehnt einen Bucket mit Standard-Aufbewahrung ab.
- Geben Sie dem Zugriffsschlüssel kein Recht, die Governance-Aufbewahrung zu umgehen, und keines, die Object-Lock- oder
  Versionierungs-Einstellungen des Buckets zu ändern. Dann kann selbst der Schlüssel nicht entfernen, was gesperrt ist.
- Halten Sie die Uhr des Backup-Servers (oder Proxys) richtig, zum Beispiel mit NTP. Die Sperrzeiten kommen von seiner
  Uhr; der Bucket-Test lehnt eine Abweichung von mehr als fünf Minuten ab.

**Lock mode:**

| Modus | Wer einen Restore-Point vor seiner Zeit löschen kann |
|---|---|
| Compliance (Standard) | Niemand, auch nicht die Administratoren des Anbieters. Die Zeit lässt sich nicht verkürzen. |
| Governance | Nur ein Benutzer mit dem Recht, die Governance-Aufbewahrung zu umgehen. |

**Immutable for (days):** 1 bis 3650. Wählen Sie mindestens so viele Tage, wie der Job Restore-Points aufbewahrt, plus
die Zeit, die Sie brauchen, um einen Angriff zu bemerken.

**Was dann geschieht:**

- Jeder Restore-Point und jedes SQL-Server-Backup ist ab seinem Ende für die gewählten Tage gesperrt. Die Liste der
  Restore-Points zeigt **immutable until …**, und **Delete restore point** ist bis dahin ausgegraut.
- Die Aufbewahrung entfernt einen Restore-Point erst nach seiner Zeit. Bis dahin sagt das Job-Protokoll, dass er
  bleibt.
- Die Daten, die ein Restore-Point nutzt, sind mindestens genauso lange gesperrt. backdafuckup verlängert diese Sperren
  etwa einmal pro Woche; Pack-Dateien bleiben deshalb bis zu eine Woche länger als die Restore-Points, die sie nutzen.
  Planen Sie den Platz im Bucket dafür ein.
- Die Liste der Repositorys zeigt **immutable *n* days (*Modus*)** in der Spalte **Protection**.

**Wenn Restore-Points verschwinden:** Fehlen beim Öffnen des Repositorys Restore-Points im Bucket, die die Konsole
kennt, hat sie jemand außerhalb von backdafuckup gelöscht. Die Zeile des Repositorys zeigt dazu einen Fehler, und die
Restore-Points bleiben in der Konsole. Ihre gesperrten Versionen liegen weiter im Bucket. Ändern Sie sofort den
Zugriffsschlüssel des Repositorys und [setzen Sie das Repository dann zurück](#roll-back).

Wurde auch die `repo.json` des Repositorys gelöscht oder überschrieben, öffnet es sich nicht. Seine Zeile sagt, dass es
angegriffen aussieht und wann die `repo.json` geändert wurde, nach der Uhr des Dienstes. Der Angriff kann früher begonnen
haben: Setzen Sie es auf einen Zeitpunkt davor zurück und prüfen Sie in der Vorschau, wie viele Restore-Points
zurückkommen.

## Nach einem Angriff zurücksetzen {#roll-back}

Wer den Zugriffsschlüssel des Repositorys hat, kann Objekte hinter Löschmarkern verstecken, sie mit neuen Versionen
überschreiben und eigene Objekte hinzufügen. Die gesperrten Versionen bleiben. **Roll back** bringt den Ordner im Bucket
auf den Stand eines Zeitpunkts, den Sie wählen:

- Die Version jedes Objekts von diesem Zeitpunkt wird wieder die aktuelle. Neuere Versionen und Löschmarker werden
  gelöscht. Wo eine neuere Version gesperrt ist, wird die Version von damals über sie zurückkopiert.
- Objekte, die nach diesem Zeitpunkt geschrieben wurden, werden gelöscht oder, wo sie gesperrt sind, versteckt.
- Der Index wird beim nächsten Öffnen des Repositorys aus den Pack-Dateien neu aufgebaut.

Sie brauchen die Rolle Administrator.

1. Ändern Sie den Zugriffsschlüssel des Repositorys beim Anbieter und tragen Sie den neuen unter
   **Object storage settings…** ein. Das geht auch, solange das Repository angegriffen ist.
2. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Roll back…**.
3. **Back to (local time):** ein Zeitpunkt nach dem letzten Backup, das Sie behalten wollen, und vor den Löschungen.
4. Wählen Sie **Preview** und lesen Sie, was zurückkäme und was entfernt würde.
5. Wählen Sie **Roll back** und bestätigen Sie.

Setzen Sie zurück, wenn nichts das Repository nutzt: Solange ein Job, ein Restore oder ein Aufräumlauf es nutzt, wird
das Zurücksetzen abgelehnt, und bis es endet, bleibt das Repository geschlossen. Auf einem Proxy setzt der Proxy zurück.
Backups, die nach dem gewählten Zeitpunkt geschrieben wurden, werden ebenfalls entfernt, sofern sie nicht gesperrt sind;
wählen Sie den Zeitpunkt sorgfältig.

## Die Einstellungen eines S3-Repositorys ändern {#change-the-settings-of-an-s3-repository}

Nutzen Sie das für neue Schlüssel, einen neuen Namen des Endpunkts, ein anderes Zertifikatsvertrauen, das Kontingent
oder die Regeln für das Umpacken, oder wenn die Daten des Repositorys auf einen anderen Endpunkt oder Bucket verschoben
wurden.

1. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Object storage settings…**.
2. Ändern Sie, was Sie brauchen. Lassen Sie **Secret key** leer, um das gespeicherte Geheimnis zu behalten.
3. Wählen Sie **Test**, dann **Save**.

Endpunkt, Bucket und Ordner müssen genau dieses Repository enthalten. Es wird mit den neuen Einstellungen neu geöffnet.
Wenn ein Proxy das Repository hält, werden die neuen Einstellungen nur behalten, wenn der Proxy das Repository mit ihnen
öffnen kann. Unveränderliche Restore-Points bleiben, wie sie beim Hinzufügen des Repositorys eingestellt wurden.

## Was Sie von Objektspeicher erwarten können {#what-to-expect-from-object-storage}

- Backups sammeln neue Daten in Pack-Dateien auf dem Datenträger des Servers (oder des Proxys, der das Repository hält)
  und laden jedes Pack hoch, sobald es voll ist. Ein Restore-Point ist vollständig, sobald sein letzter Teil hochgeladen
  ist.
- Restores ganzer VMs lesen pro Anfrage große Teile eines Packs. Das Durchsuchen von Dateien und Instant Recovery lesen
  Stück für Stück. Über das Internet ist beides langsamer als aus einem Verzeichnis.
- **Verify all data** lädt alles herunter, was es prüft. Manche Anbieter berechnen das als ausgehenden Datenverkehr.
- Aufräumläufe löschen Pack-Dateien, die nichts mehr nutzt, sofort. Ein Pack, das noch teilweise genutzt wird, wird erst
  ab dem eingestellten Anteil ungenutzter Daten neu geschrieben und erst, wenn es älter als die Mindestspeicherdauer
  ist. Pro Lauf werden höchstens 64 GiB neu geschrieben; der Rest folgt in späteren Läufen.

## Ein S3-Repository entfernen {#remove-an-s3-repository}

Wenn Sie ein S3-Repository aus der Konsole entfernen, bleiben seine Daten im Bucket. Fügen Sie denselben Ordner wieder
hinzu, wird es mit seinen Restore-Points importiert. Die Schritte sind dieselben wie bei jedem Repository:
[Ein Repository aus der Konsole entfernen](repositories.md#remove-a-repository-from-the-console).
