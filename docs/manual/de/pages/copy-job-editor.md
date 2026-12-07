---
routes: [/copy-jobs/new, /copy-jobs/{Id:guid}]
manual: copy-jobs#create-a-copy-job
translated-from: 8974d298f43b
---
# Copy Job

Kopiert die Restore-Points von Backup-Jobs in ein anderes Repository, mit einer eigenen Aufbewahrung.

## Alle {#everyone}
- Ohne die Rolle Administrator können Sie die Einstellungen ansehen, aber nicht speichern.

## Administrator {#administrator}
- **Into repository** muss ein anderes Repository sein als das der Backup-Jobs, mit derselben Chunk-Größe.
- **Right after each run of a backup job (and its SQL Server backups)** oder **On a schedule**; ein Zeitfenster und
  **At most MB/s (empty: no limit)** halten Kopien tagsüber von einer langsamen Leitung fern.
- **Restore points**, **Weekly**, **Monthly** und **Yearly** sind die eigene Aufbewahrung der Kopien. Nur was sie
  behält, wird kopiert.
- **Remove** löscht den Copy-Job; seine Kopien bleiben als Restore-Points, bis sie gelöscht werden.
