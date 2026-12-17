---
routes: [/sessions/{Id:guid}]
manual: history#read-a-session
translated-from: 867670485806
---
# Session

Eine Session mit ihren Kennzahlen, ihrem Durchsatz, Datenpfad, ihren Objekten und ihrem Log.

## Alle {#everyone}
- **Log** sagt Zeile für Zeile, was geschehen ist. Ein fehlgeschlagenes Objekt zeigt seinen Fehler unter **Objects**.
- **Data path** zeigt den Weg, den die Daten genommen haben: Wechseln Sie zwischen **Collapsed**, **Stages** und
  **Networks**. Der Engpass ist oben genannt.
- **Throughput** zeichnet die Raten über die Laufzeit; **As a table** listet sie.
- In **Disks** ist ein vollständiges Lesen mit `*` markiert; fahren Sie mit der Maus darüber, um den Grund zu sehen.
- Ein Lauf eines Jobs zeigt **Run n of m**: Die Pfeile öffnen den Lauf davor und danach, und **Edit job**
  (**Job settings**) öffnet den Job.

## SQL publisher {#sql-publisher}
- **Unpublish** entfernt eine Datenbank, die Sie bereitgestellt haben; Änderungen an ihr werden verworfen.

## Restore operator {#restore-operator}
- **Stop** beendet einen laufenden Restore, Datei-Restore oder eine laufende Instant Recovery.

## Operator {#operator}
- **Stop** beendet einen laufenden Backup-, Copy- oder Tape-Job.
