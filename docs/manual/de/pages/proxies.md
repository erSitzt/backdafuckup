---
routes: [/infrastructure/proxies]
manual: proxies#add-a-linux-proxy
translated-from: ee0744ba11d2
---
# Backup Proxies

Maschinen, die für den Backup-Server Datenträger lesen und schreiben: vSphere-Proxy-VMs, Server mit SAN-Zugriff und
Proxys, die Repositories oder Tape-Laufwerke halten.

## Alle {#everyone}
- **Can** zeigt, was jeder Proxy kann. **SAN:** mit einer Zahl heißt, dass Einstellungen für Backups aus
  Storage-Snapshots fehlen; die Liste unter der Zeile sagt, welche.
- Der iSCSI-Initiatorname unter der Zeile eines Proxys gehört in sein Host-Objekt auf jedem Storage-Array.

## Administrator {#administrator}
- **Add proxy** legt ein Installations-Token an und zeigt den Befehl, den Sie auf der Proxy-Maschine ausführen (Linux
  oder Windows).
- **Repository disks** macht aus einer leeren LUN Ihres Speichers einen Datenträger für Repositories auf dem Proxy.
- **Only when named** behält einen Proxy den Jobs vor, die ihn nennen; **Tape on** lässt ihn seine Tape-Laufwerke
  bereitstellen.
- Der Schlüssel-Knopf legt ein neues Installations-Token an; der aktuelle Schlüssel des Proxys funktioniert nicht mehr,
  bis er sich erneut registriert.
