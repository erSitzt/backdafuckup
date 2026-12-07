---
routes: [/infrastructure/computers]
manual: computers#install-the-agent-on-computers
translated-from: db5d99b92c5b
---
# Computers

Physische Computer, die vom Agenten auf ihnen gesichert werden: jeder feste Datenträger als Image oder gewählte Ordner
Datei für Datei.

## Alle {#everyone}
- **Agent** zeigt, ob der Agent eines Computers online ist und wann er zuletzt gesehen wurde. Ein Agent, der sich gerade
  aktualisiert, kann erst sichern, wenn er fertig ist.
- **Last backup** zeigt, wann jeder Computer zuletzt gesichert wurde.

## Administrator {#administrator}
- **Install the agent on computers**: Geben Sie Hostnamen oder Adressen ein, wählen Sie einen **Windows administrator**
  und dann **Install**. Die Session wartet, bis sich jeder Agent meldet.
- **New computer job** oder **New job for it** neben einem Computer ohne Backup legt einen Backup-Job für Computer an.
- **Add an agent's machine as a computer** fügt eine VM auf einem Hypervisor hinzu, der nicht verbunden ist, oder eine
  VM für Tests.
- **Guest agents and setup** führt zum Setup-Paket, für Installationen per Gruppenrichtlinie oder Softwareverteilung.
