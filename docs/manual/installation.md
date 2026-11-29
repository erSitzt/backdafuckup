---
audience: [administrator]
group: reference
order: 20
---
# Installation

This chapter installs the backup server on Linux or Windows and creates the first administrator. It is for
administrators.

You need:

- a machine that meets the [requirements](requirements.md#the-backup-server);
- PostgreSQL 15 or later, usually on the same machine;
- the source code of backdafuckup and the .NET 10 SDK on the machine where you build the server. The server is built
  self-contained, so the backup server itself needs no .NET.

## Before you start: the catalog database

Create a database user and a database for the catalog. The server creates its tables itself at its first start.

On Linux:

```bash
sudo -u postgres createuser --pwprompt backdafuckup
sudo -u postgres createdb --owner backdafuckup backdafuckup
```

On Windows, create the same with pgAdmin or `psql`: a login role `backdafuckup` with a password, and a database
`backdafuckup` that it owns.

## Install on Linux

1. Build the server, in the folder of the source code:

   ```bash
   dotnet publish src/Backdafuckup.Server -c Release -r linux-x64 --self-contained -o publish/linux
   ```

2. Create the user the service runs as:

   ```bash
   sudo useradd --system --home /var/lib/backdafuckup backdafuckup
   ```

3. Copy the program:

   ```bash
   sudo mkdir -p /opt/backdafuckup /etc/backdafuckup
   sudo cp -r publish/linux/* /opt/backdafuckup/
   ```

4. Copy the example configuration:

   ```bash
   sudo cp deploy/linux/appsettings.example.json /etc/backdafuckup/appsettings.json
   ```

5. Open `/etc/backdafuckup/appsettings.json` and set the database's password in the connection string (see
   [Catalog database](configuration.md#catalog-database)). The file holds that password, so let only root and the
   service read it:

   ```bash
   sudo chown root:backdafuckup /etc/backdafuckup/appsettings.json
   sudo chmod 640 /etc/backdafuckup/appsettings.json
   ```

6. Copy the service unit:

   ```bash
   sudo cp deploy/linux/backdafuckup.service /etc/systemd/system/
   ```

7. Open `/etc/systemd/system/backdafuckup.service` and list every directory that will hold a repository in
   `ReadWritePaths`, for example `/mnt/backup`. The service may write only to its own directories and to these. Write a
   `-` before a path that may not exist yet (`-/mnt/backup`); without it, systemd does not start the service while the
   path is missing.
8. Start the service:

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now backdafuckup
   ```

9. Read the setup token for the [first sign-in](#first-sign-in):

   ```bash
   sudo journalctl -u backdafuckup | grep "setup token"
   ```

If the server has a host firewall, allow TCP 9555 in it. The other ports you may need are in
[Network ports](requirements.md#network-ports).

The supplied unit also lets the service use tape drives (the group `tape`) and bind port 111 for the NFS server of
instant recovery.

## Install on Windows

1. Build the server, in the folder of the source code:

   ```powershell
   dotnet publish src/Backdafuckup.Server -c Release -r win-x64 --self-contained -o publish\win
   Copy-Item deploy\windows\install-service.ps1 publish\win\
   ```

2. If you built it on another machine, copy the folder `publish\win` to the backup server.
3. On the backup server, create the configuration file `%ProgramData%\backdafuckup\appsettings.json` with the connection
   to the catalog database (see [Catalog database](configuration.md#catalog-database)):

   ```json
   {
     "ConnectionStrings": {
       "Catalog": "Host=localhost;Database=backdafuckup;Username=backdafuckup;Password=CHANGE-ME"
     }
   }
   ```

4. Start PowerShell as administrator and run the installation script from the copied folder:

   ```powershell
   .\publish\win\install-service.ps1
   ```

5. Allow the console's port in the Windows Firewall:

   ```powershell
   New-NetFirewallRule -DisplayName "backdafuckup 9555" -Direction Inbound -Protocol TCP -LocalPort 9555 -Action Allow
   ```

6. Read the setup token for the [first sign-in](#first-sign-in):

   ```powershell
   Get-Content "$env:ProgramData\backdafuckup\setup-token"
   ```

The script copies the program to `C:\Program Files\backdafuckup`, creates the service `backdafuckup` (delayed automatic
start, restarted after a failure) and starts it. The folder `%ProgramData%\backdafuckup` holds the configuration, the
key ring that protects stored passwords, and the logs: give only administrators access to it.

For instant recovery, the script also adds firewall rules for the NFS server's ports, limited to the hosts' addresses:

```powershell
.\publish\win\install-service.ps1 -InstantRecoveryFirewall -NfsClients 192.0.2.11,192.0.2.12
```

Without `-NfsClients`, the rules allow any address. The NFS server itself stays off until you turn it on (see the
[configuration reference](configuration.md#instant-recovery-and-its-nfs-server)).

> [!TIP]
> The source code also has a script that installs or updates a Windows backup server from a Linux machine, PostgreSQL
> included (in `scripts/deploy`, with its own README).

## First sign-in

1. Open `https://<server>:9555` in a browser, for example `https://backup01.example.com:9555`.
2. The browser warns about the server's self-signed certificate. Check that you reached the right server and accept it,
   or [use your own certificate](#the-servers-certificate).
3. The console shows **Welcome to backdafuckup**. Enter the **Setup token**.
4. Enter the **Administrator user name**; it suggests `admin`.
5. Enter a **Password (at least 12 characters)** and the same again under **Repeat password**.
6. Select **Create administrator**. You are signed in.

The setup token is printed in the server log and stored in the file `setup-token` in the server's data directory
(`/var/lib/backdafuckup` on Linux, `%ProgramData%\backdafuckup` on Windows). It works only until the first
administrator exists.

## The server's certificate

The server makes a self-signed certificate for its host name, its fully qualified name, `localhost` and its addresses.
It issues it again with the same key shortly before it expires and when the host's name changes. Guest agents, backup
proxies and mover pods pin that key, so they keep trusting the server.

To use a certificate of your own certificate authority instead, see
[Web server, port and certificate](configuration.md#web-server-port-and-certificate).

## When the server does not start

At its start the server waits up to 3 minutes for the catalog database, for example while PostgreSQL is still starting
at boot, and logs each attempt with host and port. A wrong password or database name stops it at once. Look into the
log:

- Linux: `sudo journalctl -u backdafuckup`, or the files in `/var/log/backdafuckup`.
- Windows: the files in `%ProgramData%\backdafuckup\logs`.

More problems and their solutions are in [Troubleshooting](troubleshooting.md#the-server-and-the-console).

## Next steps

1. Follow [Getting started](getting-started.md): a repository, a source, a job, a first restore.
2. Add users or connect Active Directory or an identity provider: [Users, roles and sign-in](users-and-roles.md).
3. Back up the server's key ring: [The backup server itself](server.md).
