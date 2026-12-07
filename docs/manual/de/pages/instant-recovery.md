---
routes: [/instant-recovery]
manual: instant-recovery#start-an-instant-recovery
translated-from: e3c5bd0e63e1
---
# Instant Recovery

VMs und Computer, die direkt aus einem Restore-Point laufen. Verschieben Sie sie im laufenden Betrieb auf den
Produktionsspeicher, oder beenden Sie sie.

## Alle {#everyone}
- **Written** zeigt, was eine VM in das Overlay des Backup-Servers geschrieben hat, gemessen an ihrem Limit.
- **Finished** listet die Instant Recoveries, die migriert, beendet wurden oder fehlgeschlagen sind; **Session log**
  öffnet ihr Log.

## Restore operator {#restore-operator}
- Starten Sie eine aus einem Restore-Point: **Restore** → **Entire VM** → der Link **Instant recovery**, oder für einen
  Computer **Instant recovery as a VM (vSphere or XCP-ng)**.
- **Migrate** verschiebt eine laufende VM im laufenden Betrieb auf einen **Datastore** oder ein **SR**; danach ist sie
  eine gewöhnliche VM.
- **Stop** entfernt die VM: Was sie geschrieben hat, geht verloren.
- Lassen Sie **Connect the NICs at power-on** ausgeschaltet, solange die ursprüngliche VM vielleicht noch mit denselben
  Adressen läuft.

## Administrator {#administrator}
- Wenn die Seite sagt, dass Instant Recovery aus ist, schalten Sie den NFS-Server in der Konfiguration des
  Backup-Servers ein und lassen Sie die Hosts ihn auf den Ports 111, 2049 und 20048 erreichen.
