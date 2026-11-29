---
routes: [/infrastructure/agents]
manual: guest-agents#install-the-agent-from-the-console
---
# Guest Agents

The agent in Windows VMs freezes the applications while the snapshot is taken, so backups are application-consistent.
Install it here or with the setup package.

## Everyone
- VMs with an agent come first. **VMs without agent** lists the others too; **Filter VMs** finds a VM by name.
- An agent is **online**, **offline**, **updating** (after a server update) or **not installed**.

## Operator
- The test button in an agent's row checks VSS in the VM: it prepares, freezes for a moment and thaws, without a
  snapshot.

## Administrator
- Under **Settings**, enter the **Address under which the guests reach this server** first; the agents connect to it.
- Select VMs, choose the **Windows credentials**, then select **Install agent**.
- **Download setup** gives a ZIP file for group policy or software distribution. It holds the enrollment secret: share
  it only with the computers that need it.
- The unlink button in a row forgets an agent; a running agent registers again with the enrollment secret.
