---
routes: [/backups]
manual: restore#find-a-restore-point
translated-from: 1dbc598e21ec
---
# Backups & Restore

Jede gesicherte VM, jeder Computer und jeder Kubernetes-Namespace mit seinem neuesten Restore-Point. Klappen Sie eine
Zeile auf, um alle ihre Restore-Points zu sehen und aus jedem davon wiederherzustellen.

## Alle {#everyone}
- **By job** und **By VM** (**By VM or namespace**, wenn es Namespaces gibt) wechseln die Gruppierung. Die Suche und die
  Filter schränken die Liste ein, zum Beispiel **State** → **Missed a run** oder **Contains** → **SQL Server**.
- Die Chips fassen einen Restore-Point zusammen: **application-consistent** oder **crash-consistent**, **RAM**, **AD**,
  **copy**, **on tape**. Fahren Sie mit der Maus über einen Chip, um zu sehen, was er bedeutet.
- Filter, Gruppierung und Sortierung sind Teil der Adresse: Setzen Sie ein Lesezeichen auf eine gefilterte Ansicht, um
  sie wieder zu öffnen.

## Restore operator {#restore-operator}
- **Restore** in einer Zeile stellt aus dem neuesten Restore-Point wieder her; **Restore** in der aufgeklappten Liste aus
  diesem.
- Das Menü bietet an, was der Restore-Point enthält: **Entire VM**, **Files and folders**, **SQL Server databases**,
  **Active Directory objects** oder für einen Namespace **Namespace, apps or PVCs**.
- Ein ausgegrauter Eintrag braucht eine andere Rolle oder die Rolle auf einer Gruppe, die die VM enthält; fahren Sie mit
  der Maus darüber, um zu sehen, welche.

## Operator {#operator}
- **Verify all data** im Menü eines Restore-Points (**⋮**) liest und prüft jeden seiner Blöcke.

## Administrator {#administrator}
- **Delete restore point** im selben Menü entfernt einen Restore-Point endgültig. Einen Restore-Point mit
  **immutable until …** (S3 Object Lock) erst danach.
