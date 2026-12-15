---
routes: [/infrastructure/repositories/{Id:guid}]
manual: repositories#open-a-repository
translated-from: 1e510a2de9c5
---
# Repository

Was ein Repository enthält, nach Job und Objekt; bei einem Scale-out-Repository auch seine Extents und Ketten.

## Alle {#everyone}
- Die Kacheln zeigen den freien Platz, die Restore-Points, was sie gespeichert haben, und die Datenreduktion; darunter
  folgen die Einstellungen des Repositorys und seine letzte Wartung.
- **Contents** listet die Backups nach Backup-Job, Kopier-Job und **Without job**, mit den Restore-Points und dem
  Anteil jeder VM, jedes Computers oder Namespaces; **Show in Backups** im Menü (**⋮**) einer Zeile öffnet sie auf der
  Seite Backups.
- Bei einem Scale-out-Repository zeigt **Extents** den Zustand, den freien Platz und die Ketten jedes Extents;
  **Chains** zeigt, auf welchen Extent die neuen Daten jeder Kette gehen und warum.

## Operator {#operator}
- **Import missing restore points** fügt die Restore-Points hinzu, die das Repository enthält, die Konsole aber nicht
  kennt.

## Administrator {#administrator}
- **Delete from disk…** im Menü (**⋮**) einer Zeile löscht alle Restore-Points eines Jobs oder eines Objekts oder alle
  Backups ohne Job (auch ihre SQL-Server-Backups), nach einer Vorschau, was geht und was bleibt.
- **Remove unreferenced data now** gibt den Platz gelöschter Restore-Points sofort frei.
- Bei einem Scale-out-Repository fügt **Add extent** ein Verzeichnis auf einem anderen Volume hinzu, und
  **Rebalance…** zeigt zuerst einen Plan. Das Menü eines Extents (**⋮**) versiegelt ihn, versetzt ihn in Wartung oder
  räumt ihn; das Menü einer Kette verschiebt sie auf einen anderen Extent. **Settings** legt den Platz fest, der für
  neue Ketten frei bleibt, und das Zeitfenster des automatischen Rebalancings.
