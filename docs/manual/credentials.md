---
audience: [administrator]
group: back-up
order: 19
---
# Credentials

backdafuckup keeps the accounts it uses inside VMs and computers under **Administration → Credentials**: Windows
accounts, Linux accounts and SQL Server logins. You need the Administrator role to add or delete them.

Passwords and keys are stored encrypted and never shown again, also not to administrators. Jobs and restores refer to a
credential by choosing it from a list, so the people who start a restore never see the password.

> [!TIP]
> A credential cannot be changed. When a password changes, add the account again, choose the new entry in the jobs that
> use it, and then delete the old entry.

## Windows credentials

Windows accounts are used:
- to install the agent over SMB (port 445): **Install agent** under **Backup Infrastructure → Guest Agents**, **Install**
  under **Sources → Computers**, and **Install the agent where it is missing, with** in a backup job;
- to restore files onto a network share (see [Files and folders](file-restore.md));
- as SQL Server account: the agent logs on with the account in the VM (see [SQL Server logins](#sql-server-logins)).

For the agent installation, the account must be an administrator on the target machines:
- A domain account in the local Administrators group works directly: `DOMAIN\user` or `user@domain`.
- Of the local accounts, only the built-in `.\Administrator` works without changes. Windows restricts network logons of
  other local administrators (User Account Control). See
  [Accounts for the push installation](guest-agents.md#accounts-for-the-push-installation).

To add a Windows account:

1. Open **Administration → Credentials**.
2. Under **Windows credentials**, select **Add credentials**.
3. Enter the **User name** and the **Password**.
4. Optionally, enter a **Description (optional)**, for example what the account is for.
5. Select **Save**.

## Linux credentials

Linux accounts are used to restore files into Linux VMs over SSH (port 22). Use `root`, or an account that may use
`sudo`.

1. Open **Administration → Credentials**.
2. Under **Linux credentials**, select **Add credentials**.
3. Enter the **User name**.
4. Enter the **Password (or a key below)**, or paste a **Private key (optional)** in OpenSSH or PEM format. If the key has
   a passphrase, enter it in **Key passphrase (optional)**.
5. If `sudo` asks for a password, enter it in **sudo password (optional)**. It is usually the same as the login password.
6. Optionally, enter a **Description (optional)**.
7. Select **Save**.

The list shows for each account whether it logs on with a password or a private key, and whether it has a sudo password.

## SQL Server logins

SQL Server logins are used to restore and publish databases, and by jobs that back up SQL Server. The agent in the VM
connects with them locally. A Windows account from [Windows credentials](#windows-credentials) works as well.

What the login needs:
- to restore or publish a database: `dbcreator`; to replace an existing database: `sysadmin`;
- as **SQL Server account** of a backup job (SQL Server snapshot or log backups): `sysadmin` on the SQL Server instances.

To add a login:

1. Open **Administration → Credentials**.
2. Under **SQL Server logins**, select **Add login**.
3. Enter the **Login name** and the **Password**.
4. Optionally, enter a **Description (optional)**.
5. Select **Save**.

## Known SSH hosts

The first SSH connection to a Linux VM trusts the VM's host key. Later connections must present the same key; a VM with
another key is refused. **Known SSH hosts** lists every trusted key with the time and the user who trusted it.

After you reinstall a VM, remove its old key: select the delete button in its row and confirm with **Forget**. The next
connection trusts whatever key the VM presents.

## Delete a credential

Select the delete button in the credential's row and confirm with **Delete**. Jobs that install the agent with a deleted
Windows account stop doing so. Check the jobs that use the account first.
