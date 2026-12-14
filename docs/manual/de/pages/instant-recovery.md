---
routes: [/instant-recovery]
manual: instant-recovery#start-an-instant-recovery
translated-from: ea4c566c4079
---
# Instant Recovery

VMs und Computer, die direkt aus einem Restore-Point laufen. Verschieben Sie sie im laufenden Betrieb auf den
Produktionsspeicher, oder beenden Sie sie.

## Alle {#everyone}
- **Written** zeigt, was eine VM in das Overlay des Backup-Servers geschrieben hat, gemessen an ihrem Limit. Unter
  Hyper-V liegen die Overlays stattdessen auf dem Speicher des Hosts.
- **Finished** listet die Instant Recoveries, die migriert, beendet wurden oder fehlgeschlagen sind; **Session log**
  öffnet ihr Log.

## Restore operator {#restore-operator}
- Starten Sie eine aus einem Restore-Point: **Restore** → **Entire VM** → der Link **Instant recovery**, oder für einen
  Computer **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V)**.
- **Migrate** verschiebt eine laufende VM im laufenden Betrieb auf einen **Datastore**, ein **SR** oder einen
  Hyper-V-Speicher (**Storage**); danach ist sie eine gewöhnliche VM. Unter Hyper-V startet die VM dabei einmal neu,
  für etwa eine Minute.
- **Stop** entfernt die VM: Was sie geschrieben hat, geht verloren.
- Lassen Sie **Connect the NICs at power-on** ausgeschaltet, solange die ursprüngliche VM vielleicht noch mit denselben
  Adressen läuft.

## Administrator {#administrator}
- Wenn die Seite sagt, dass Instant Recovery aus ist, schalten Sie den NFS-Server in der Konfiguration des
  Backup-Servers ein und lassen Sie die Hosts ihn auf den Ports 111, 2049 und 20048 erreichen. Hyper-V-Hosts brauchen
  nichts davon: Ihr Host-Agent stellt die Datenträger bereit.
