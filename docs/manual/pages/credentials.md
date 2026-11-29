---
routes: [/infrastructure/credentials]
manual: credentials
---
# Credentials

The accounts the backup server uses in VMs and computers: to install the agent, to restore files and to work with SQL
Server.

## Everyone
- Passwords and keys are stored encrypted and never shown again, not even to administrators.

## Administrator
- **Add credentials** under **Windows credentials**: an administrator account for the agent installation, written
  `DOMAIN\user`, `user@domain` or `.\Administrator`.
- **Add credentials** under **Linux credentials**: `root`, or an account that may use sudo, for file restores into Linux
  VMs.
- **Add login** under **SQL Server logins**: a login for restoring and publishing databases.
- After a Linux VM was reinstalled, delete its old key under **Known SSH hosts**.
