---
routes: [/infrastructure/storage-systems]
manual: storage-systems#add-a-storage-system
translated-from: 61871ccde2f1
---
# Storage Systems

Storage-Arrays, aus deren Snapshots Backups lesen, mit ihren Volumes, dem Zugriff der Proxys und den Optionen.

## Alle {#everyone}
- Neben dem Namen eines Arrays steht sein Typ (heute HPE Alletra Storage MP B10000; die unterstützten Typen nennt das
  Handbuch).
- Die Zeile unter dem Namen eines Arrays sagt, ob Backups es jetzt nutzen, und wenn nicht, warum.
- **Proxy access (iSCSI)** zeigt für jeden Proxy das Host-Objekt, das ihn aufführt, und ob er die iSCSI-Adressen des
  Arrays erreicht.

## Operator {#operator}
- **Test** meldet sich erneut am Array an; **Refresh mapping** liest seine Volumes und deren Datastores neu.

## Administrator {#administrator}
- **Add storage system** verbindet ein Array: seinen Typ, seine Adresse, sein Zertifikat und sein Konto.
- **Use** schaltet ein Volume für Snapshots ein; **Experimental readers** unter **Options** muss ebenfalls an sein.
- **Create host object…** zeigt die Änderung zuerst, als REST-Aufruf und als CLI-Zeile, und legt das Host-Objekt erst
  mit **Create on the array** an.
- **Turn back on** schaltet einen Reader wieder ein, den eine Abweichung ausgeschaltet hat; die nächsten Backups laufen
  im Prüfmodus.
