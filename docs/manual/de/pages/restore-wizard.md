---
routes: [/restore/{Id:guid}]
manual: restore-vm#restore-to-a-new-location
translated-from: a221bcae5997
---
# Restore Entire VM

Stellt eine ganze VM aus einem Restore-Point wieder her, über das Original oder als neue VM, in vier Schritten: Modus,
Ziel, Netzwerk und eine Zusammenfassung. Bei einem physischen Computer ist der erste Schritt seine Hardware.

## Alle {#everyone}
- Die Punkte oben gehen zu früheren Schritten zurück. Nichts geschieht vor **Restore** in der Zusammenfassung.
- Eine Warnung unter einem Schritt sagt, was noch fehlt; **Next** wartet, bis es behoben ist.

## Restore operator {#restore-operator}
- **Restore to a new location or with different settings** legt eine Kopie neben dem Original an; lassen Sie
  **Generate new MAC addresses (recommended when the original VM still exists)** eingeschaltet und halten Sie die Kopie
  vom Netzwerk fern, solange das Original läuft.
- **Restore to the original location** ersetzt eine VM, die noch existiert, nur wenn Sie die Option zum Ersetzen
  anhaken; die alte VM wird heruntergefahren und umbenannt, und ihre Jobs sichern danach die wiederhergestellte VM.
- Muss sie sofort laufen? Der Link **Instant recovery** im ersten Schritt startet die VM direkt aus dem Backup.
- Mit der Rolle auf einer Objektgruppe geht die VM nur in den Pool, das vCenter oder die Hyper-V-Verbindung zurück, aus
  dem sie gesichert wurde.
