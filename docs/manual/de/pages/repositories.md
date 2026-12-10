---
routes: [/infrastructure/repositories]
manual: repositories#add-a-directory-repository
translated-from: cb4d16646e9e
---
# Repositories

Wo die Backups gespeichert werden: Verzeichnisse auf dem Backup-Server oder auf Backup-Proxys, S3-Buckets und
Scale-out-Repositories, mit ihrem Platz und ihren Restore-Points.

## Alle {#everyone}
- Die Filterknöpfe zeigen eine Art von Repository; **Needs attention** zeigt die, die offline, zu 80 % oder mehr voll
  oder in Wartung sind oder noch eine Datei je Chunk speichern.
- **Space** zeigt den freien Platz auf dem Volume jedes Repositorys oder sein Kontingent auf S3.
- **Protection** eines S3-Repositorys zeigt, ob seine Daten verschlüsselt sind, und **immutable *n* days**, wenn seine
  Restore-Points mit S3 Object Lock aufbewahrt werden.

## Operator {#operator}
- **Import restore points missing in the catalog** im Menü eines Repositorys (**⋮**) fügt Restore-Points hinzu, die im
  Repository, aber nicht in der Konsole sind, zum Beispiel nachdem die Datenbank wiederhergestellt wurde.

## Administrator {#administrator}
- **Add repository** fügt ein Verzeichnis dieses Servers oder eines Backup-Proxys oder einen Ordner eines S3-Buckets
  hinzu. Ein Verzeichnis, das schon ein Repository enthält, wird mit seinen Restore-Points importiert. **Encryption**
  verschlüsselt ein neues Repository mit einem Schlüssel unter **Administration → Settings**, Reiter **Keys**.
- **Add extent (makes it a scale-out repository)…** verteilt ein Repository auf mehrere Volumes.
- **Remove unreferenced data now** gibt den Platz gelöschter Restore-Points sofort frei.
- **Roll back…** eines S3-Repositorys mit unveränderlichen Restore-Points bringt seinen Ordner im Bucket auf den Stand
  eines gewählten Zeitpunkts, nachdem Objekte außerhalb von backdafuckup gelöscht oder überschrieben wurden. Zuerst
  **Preview**.
- **Remove from the console (data is kept)** vergisst ein Repository; fügen Sie denselben Pfad erneut hinzu, um es zu
  importieren.
