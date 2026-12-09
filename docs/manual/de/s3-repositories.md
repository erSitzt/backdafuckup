---
audience: [administrator]
group: administration
order: 12
translated-from: 2ffff5f6c45f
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
  abbrechen.
- Der Endpunkt ist vom Backup-Server oder von dem Backup-Proxy, der das Repository hält, über HTTPS erreichbar. Sein
  Zertifikat wird von den Zertifizierungsstellen des Systems als vertrauenswürdig anerkannt, oder Sie pinnen seinen
  Schlüssel (ein Dienst mit eigenem Zertifikat).
- Lokaler Platz für einen Cache. Der Server (oder der Proxy) hält einen Cache des Index und der Metadaten des
  Repositorys auf seinem eigenen Datenträger: etwa 32 Byte pro MiB jedes Datenträgers jedes Restore-Points. Alles darin
  lässt sich aus dem Bucket neu aufbauen.
- Die Mindestspeicherdauer des Anbieters, falls er eine berechnet (zum Beispiel 90 Tage): Sie geben sie beim Anlegen des
  Repositorys ein, damit backdafuckup Daten nicht früher neu schreibt.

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
13. Wählen Sie **Test** und lesen Sie das Ergebnis (siehe unten).
14. Wählen Sie **Add**.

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
| Das Zertifikat ist nicht vertrauenswürdig | Prüfen Sie das Zertifikat, das das Ergebnis zeigt, und wählen Sie dann **Pin this key**. Das schaltet **Trust a pinned certificate key** ein und füllt **SHA-256 of the certificate's public key** aus. |
| Eine andere Installation verwendet das Repository | Haken Sie **Take it over from …** nur an, wenn diese Installation es nicht mehr verwendet. |
| Der Endpunkt ist nicht erreichbar, oder der Zugriff wird verweigert | Die Meldung nennt die Ursache: Adresse, Zertifikat oder Schlüssel. |

Jede backdafuckup-Installation erneuert jede Minute eine Lease auf ihre S3-Repositories. Ein Repository, dessen Lease
jünger als zehn Minuten ist, wird abgelehnt, außer Sie übernehmen es bewusst. Zwei Installationen dürfen nie in
dasselbe Repository schreiben.

## Die Einstellungen eines S3-Repositorys ändern {#change-the-settings-of-an-s3-repository}

Nutzen Sie das für neue Schlüssel, einen neuen Namen des Endpunkts, ein anderes Zertifikatsvertrauen, das Kontingent
oder die Regeln für das Umpacken, oder wenn die Daten des Repositorys auf einen anderen Endpunkt oder Bucket verschoben
wurden.

1. Öffnen Sie das Menü des Repositorys (**⋮**) und wählen Sie **Object storage settings…**.
2. Ändern Sie, was Sie brauchen. Lassen Sie **Secret key** leer, um das gespeicherte Geheimnis zu behalten.
3. Wählen Sie **Test**, dann **Save**.

Endpunkt, Bucket und Ordner müssen genau dieses Repository enthalten. Es wird mit den neuen Einstellungen neu geöffnet.
Wenn ein Proxy das Repository hält, werden die neuen Einstellungen nur behalten, wenn der Proxy das Repository mit ihnen
öffnen kann.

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
