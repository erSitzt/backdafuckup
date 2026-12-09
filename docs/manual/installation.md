---
audience: [administrator]
group: reference
order: 20
---
# Installation

This chapter installs the backup server on Linux or Windows and creates the first administrator. It is for
administrators.

On Windows, the setup of a release installs the server and, when the machine has none, PostgreSQL for its catalog:
see [Install on Windows with the setup](#install-on-windows-with-the-setup). Without the setup, every release also has
the server for Windows as a ZIP. On Linux, you build the server from its source code. You need:

- a machine that meets the [requirements](requirements.md#the-backup-server);
- PostgreSQL 15 or later, usually on the same machine;
- for a build: the source code of backdafuckup and the .NET 10 SDK on the machine where you build the server. The
  server is built self-contained, so the backup server itself needs no .NET.

## Install on Windows with the setup

Every release on [GitHub](https://github.com/erSitzt/backdafuckup/releases) has a setup for Windows Server 2019 or
later and Windows 10 1809 or later, x64: `backdafuckup-Setup-<version>.exe`. It installs the server as a service and,
when the machine has no PostgreSQL, PostgreSQL 17 for the catalog.

1. Download the setup and compare its checksum with the line in `SHA256SUMS.txt` of the same release:

   ```powershell
   (Get-FileHash .\backdafuckup-Setup-0.3.0.exe -Algorithm SHA256).Hash
   ```

2. Run it as administrator.
3. On **Server**, enter the HTTPS port of the console and the API (9555). For instant recovery, enter the addresses of
   the hosts that mount the server's NFS datastore, separated by commas, or `*` for any address; the setup adds firewall
   rules for the NFS server's ports. Leave the field empty if you do not use instant recovery.
4. **Catalog database** appears only when the machine has a PostgreSQL already. Enter the password of its superuser
   `postgres`. The setup creates the role and the database `backdafuckup` with a password of their own, and does not
   keep the superuser's password.
5. Keep **Open the HTTPS port in Windows Firewall** selected, unless you manage the firewall in another way.
6. The page before **Install** lists the port, the catalog database and the firewall rules. Select **Install**. Without
   a PostgreSQL, the setup downloads PostgreSQL 17 (about 330 MB) and installs it as the service `postgresql-17`,
   reachable from this machine only. The password of its superuser `postgres` is in
   `%ProgramData%\backdafuckup\postgres-superuser.txt`. If the machine lacks the Microsoft Visual C++ runtime that
   PostgreSQL needs, which a plain Windows Server does, the setup installs that too; it carries Microsoft's installer.
7. The last page shows the address of the console and where the setup token is. Continue with
   [First sign-in](#first-sign-in).

The setup writes `%ProgramData%\backdafuckup\appsettings.json` with the connection to the catalog and the port. If that
file exists already, the setup keeps it and installs no PostgreSQL: for a catalog on another server, write the file
before you run the setup (see [Catalog database](configuration.md#catalog-database)).

**Without internet access**, download `postgresql-17.11-1-windows-x64-binaries.zip` from
`https://get.enterprisedb.com/postgresql/` on another machine and give it to the setup:
`backdafuckup-Setup-<version>.exe /PGZIP=C:\temp\postgresql-17.11-1-windows-x64-binaries.zip`. The setup accepts only
that file, by its checksum.

**Unattended**, for example from a software distribution:

```powershell
.\backdafuckup-Setup-0.3.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NFSCLIENTS=192.0.2.11,192.0.2.12
```

| Parameter | Meaning |
|---|---|
| `/PORT=<port>` | The HTTPS port instead of 9555. |
| `/PGZIP=<file>` | The PostgreSQL ZIP downloaded beforehand. |
| `/PGPASSWORDFILE=<file>` | A file with the password of the superuser `postgres`, when the machine has a PostgreSQL already. |
| `/NOFIREWALL` | No firewall rule for the HTTPS port. |
| `/NFSCLIENTS=<addresses>` | Firewall rules for the NFS server of instant recovery, from these addresses (`*`: any). |
| `/FORCE` | Update even while sessions run; they are interrupted. |
| `/LOG=<file>` | The setup's log in this file instead of `%TEMP%\Setup Log <date>.txt`. |

**To remove the server**, uninstall **backdafuckup** in the Windows settings (**Apps**). That stops and deletes the
service and its firewall rules, and asks whether to delete `%ProgramData%\backdafuckup` too: the configuration, the key
ring, the certificate and the logs, and the superuser's password of a PostgreSQL that the setup installed. PostgreSQL
with the catalog and the repositories stay. Keep the folder if you may install the server again: with the key ring, the
stored passwords stay readable, and the setup needs the superuser's password for the PostgreSQL that stayed. To update,
see [Update the server](server.md#update-the-server).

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

Without the setup, from the ZIP of a release or from the source code:

1. Get the server in one of two ways:
   - **From a release:** download `backdafuckup-<version>-win-x64.zip` from the release on
     [GitHub](https://github.com/erSitzt/backdafuckup/releases) and compare its checksum with the line in
     `SHA256SUMS.txt`. Unblock the ZIP before you unpack it; otherwise Windows blocks the installation script in it,
     because it came from the internet:

     ```powershell
     (Get-FileHash .\backdafuckup-0.4.0-win-x64.zip -Algorithm SHA256).Hash
     Unblock-File .\backdafuckup-0.4.0-win-x64.zip
     Expand-Archive .\backdafuckup-0.4.0-win-x64.zip publish\win
     ```

     The ZIP of 0.3.0 lacks the installation script: take `deploy\windows\install-service.ps1` from the source code of
     that release and copy it into `publish\win`.
   - **From the source code:** build the server in the folder of the source code:

     ```powershell
     dotnet publish src/Backdafuckup.Server -c Release -r win-x64 --self-contained -o publish\win
     Copy-Item deploy\windows\install-service.ps1 publish\win\
     ```

2. If you got it on another machine, copy the folder `publish\win` to the backup server.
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

   The script installs and starts the service and allows its port, 9555, in the Windows Firewall. With another port
   (`Server:HttpsPort`), add `-HttpsPort <port>`; with `-NoFirewall` it leaves the firewall as it is.

5. Read the setup token for the [first sign-in](#first-sign-in):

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
5. Enter a **Password** and the same again under **Repeat password**.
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
