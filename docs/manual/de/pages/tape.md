---
routes: [/infrastructure/tape]
manual: tape
translated-from: f39a7344808f
---
# Tape

Tape-Libraries und einzelne Laufwerke mit ihren Kassetten, die Media-Pools und Schlüssel, Tape-Jobs, die Kopien auf
Tape und die Tape-Agenten.

## Restore operator {#restore-operator}
- Auf **On tape** liest **Bring back…** eine Kopie als eigenen Restore-Point in ein Repository.
- **Restore VM…** stellt eine VM direkt vom Tape wieder her, über einen Cache auf dem Backup-Server.

## Operator {#operator}
- **Inventory** liest, wo jede Kassette ist. Wählen Sie einen Slot für **Load into** (in ein Laufwerk laden),
  **Unload** oder **Export to a mail slot**; **Import** erscheint, wenn Kassetten in den Mail-Slots warten.
- Auf **Media** liest das Menü einer Kassette ihr Label oder markiert sie als frei oder beschädigt.
- **Run now** auf **Tape jobs** startet einen Tape-Job.

## Administrator {#administrator}
- **Add library** durchsucht diesen Server, einen Tape-Agenten oder einen Backup-Proxy nach Wechslern und Laufwerken.
- **Media pools** enthält die Pools und die **Keys**. Laden Sie jede Schlüsseldatei mit **Key file (once)** herunter und
  bewahren Sie sie getrennt von den Tapes auf.
- **Add tape job** kopiert Restore-Points von Backup-Jobs in einen Pool. **Tape agents** fügt Linux-Hosts hinzu, deren
  Libraries der Server nicht selbst erreicht.
