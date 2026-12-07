---
routes: [/infrastructure/agents]
manual: guest-agents#install-the-agent-from-the-console
translated-from: 55210a71cced
---
# Guest Agents

Der Agent in Windows-VMs friert die Anwendungen ein, während der Snapshot gemacht wird, sodass Backups
anwendungskonsistent sind. Installieren Sie ihn hier oder mit dem Setup-Paket.

## Alle {#everyone}
- VMs mit einem Agenten stehen zuerst. **VMs without agent** listet auch die anderen; **Filter VMs** findet eine VM über
  ihren Namen.
- Ein Agent ist **online**, **offline**, **updating** (nach einem Server-Update) oder **not installed**.

## Operator {#operator}
- Der Test-Knopf in der Zeile eines Agenten prüft VSS in der VM: Er bereitet vor, friert kurz ein und taut wieder auf,
  ohne Snapshot.

## Administrator {#administrator}
- Geben Sie unter **Settings** zuerst die **Address under which the guests reach this server** ein; die Agenten
  verbinden sich mit ihr.
- Wählen Sie VMs, wählen Sie die **Windows credentials** und dann **Install agent**.
- **Download setup** liefert eine ZIP-Datei für Gruppenrichtlinien oder Softwareverteilung. Sie enthält das
  Registrierungsgeheimnis: Geben Sie sie nur an die Computer weiter, die sie brauchen.
- Der Trenn-Knopf in einer Zeile vergisst einen Agenten; ein laufender Agent registriert sich mit dem
  Registrierungsgeheimnis erneut.
