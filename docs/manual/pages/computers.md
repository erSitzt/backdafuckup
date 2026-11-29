---
routes: [/infrastructure/computers]
manual: computers#install-the-agent-on-computers
---
# Computers

Physical computers backed up by the agent on them: every fixed disk as an image, or chosen folders file by file.

## Everyone
- **Agent** shows whether a computer's agent is online, and when it was last seen. An agent that is updating cannot back
  up until it is done.
- **Last backup** shows when each computer was last backed up.

## Administrator
- **Install the agent on computers**: enter host names or addresses, choose a **Windows administrator**, then select
  **Install**. The session waits until each agent reports.
- **New computer job**, or **New job for it** beside a computer without a backup, creates a backup job for computers.
- **Add an agent's machine as a computer** adds a VM on a hypervisor that is not connected, or a VM for tests.
- **Guest agents and setup** leads to the setup package, for installations by group policy or software distribution.
