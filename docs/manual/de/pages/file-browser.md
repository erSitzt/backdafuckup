---
routes: [/files/{RestorePointId:guid}]
manual: file-restore#open-a-restore-point
translated-from: 0b8679f5289c
---
# Restore Files

Die Volumes und Ordner eines Restore-Points, direkt aus dem Backup gelesen. Laden Sie Dateien herunter oder stellen Sie
sie in die VM oder auf eine Netzwerkfreigabe wieder her.

## Alle {#everyone}
- Wählen Sie links ein Volume oder einen Ordner oder in der Liste einen Ordner, um ihn zu öffnen. Ein ausgegrautes
  Volume lässt sich nicht lesen; fahren Sie mit der Maus darüber, um den Grund zu sehen.
- Der Browser schließt nach einer Weile ohne Nutzung, wenn Sie **Close** wählen und wenn Sie die Seite verlassen.

## Restore operator {#restore-operator}
- Haken Sie Dateien und Ordner an, dann **Download** (eine Datei) oder **Download ZIP** (mehrere oder Ordner).
- **Restore…** kopiert die Auswahl auf eine Netzwerkfreigabe oder zurück in die VM, über ihren Gast-Agenten (Windows)
  oder über SSH (Linux).
- **Keep existing files and restore as RESTORED-\<name\>** überschreibt nie eine Datei auf dem Ziel.
- Mit der Rolle auf einer Objektgruppe gehen Dateien nur über den Agenten zurück in die VM oder den Computer oder als
  Download.
