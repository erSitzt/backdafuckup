---
audience: [administrator]
group: administration
order: 80
---
# The backup server itself

The backup server holds the catalog of everything it backs up, and the keys to the passwords it stores. This chapter
says what to back up on the server, how to bring it back after a loss, how to update it and how to move it to another
machine.

This chapter is for administrators with access to the server's operating system and its PostgreSQL database.

## What the server keeps where

| What | Linux | Windows |
|---|---|---|
| Program | `/opt/backdafuckup` | `%ProgramFiles%\backdafuckup` |
| Configuration (`appsettings.json`) | `/etc/backdafuckup` | `%ProgramData%\backdafuckup` |
| Data: the [key ring](glossary.md#key-ring) (`keys`), the HTTPS certificate (`server-certificate.pfx`), the installation id (`installation-id`), caches of S3 repositories, exported SQL Server databases, instant recovery data | `/var/lib/backdafuckup` | `%ProgramData%\backdafuckup` |
| Logs | `/var/log/backdafuckup` | `%ProgramData%\backdafuckup\logs` |
| Catalog: sources, jobs, users, credentials, restore points, history, the tape catalog | the PostgreSQL database | the PostgreSQL database |
| Backup data | the repositories | the repositories |

- The key ring encrypts every password and secret the server stores: of pools, vCenters and clusters, credentials,
  S3 keys, storage system accounts, sign-in providers and tape keys. Without it, all of them must be entered again.
- The certificate is the server's HTTPS certificate. Guest agents, proxies and the other agents trust exactly its
  key. The server renews it with the same key before it expires and when its host name changes.
- The installation id identifies this installation to its S3 repositories, which it holds with a lease.

## Back up the server

The repositories hold your backups, and each describes itself. What the repositories do not have is the catalog and the
key ring. Back up:

1. The catalog database, every day, for example with `pg_dump`:

   ```bash
   sudo -u postgres pg_dump -Fc -f /var/backups/backdafuckup-catalog.dump backdafuckup
   ```

2. The key ring, as an export (see [Export the key ring](#export-the-key-ring)). Export it again when the server
   gains a new key, about every 90 days: **Home** then says so.
3. The certificate and the installation id: `server-certificate.pfx` and `installation-id` in the data directory.
4. The configuration, `appsettings.json`.

Keep the copies away from the server. Keep the key ring's file and its passphrase apart from each other.

## Export the key ring

The key ring encrypts every password and secret the server stores. Its export is a file encrypted with a passphrase
that you choose. With the file and the passphrase, a new server reads the stored secrets, on Linux and on Windows.

> [!IMPORTANT]
> On Windows, the key ring in the data directory is protected with a key of the Windows installation itself: a copy of
> the folder can be read only by that same installation, for example after you restore the whole machine from an image.
> Only the export brings the key ring to another machine.

You need the Administrator role.

1. Open **Administration → Settings** and the tab **Key ring**.
2. Enter a passphrase of at least 12 characters, twice.
3. Select **Export**. Deriving the key from the passphrase takes a few seconds; then the browser saves the file
   `backdafuckup-keys-<date>.bdfukeys`.

The tab shows when the key ring was last exported, by whom, and whether that export still holds every key. The server
adds a new key about every 90 days and encrypts the secrets stored from then on with it. Until you export again,
**Home** lists "The key ring has a key that its last export lacks" under **Needs attention**, and the step
**Export the server's key ring** of **Getting started** is open again.

On the server host, the command `export-keys` writes the same file, for example from a scheduled task. It asks for
the passphrase twice; from a pipe it reads the first line. Copy the file away from the server afterwards.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup export-keys /var/lib/backdafuckup/backdafuckup-keys.bdfukeys
```

Windows, in a PowerShell started as administrator:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" export-keys D:\backup\backdafuckup-keys.bdfukeys
```

Without the passphrase, the file cannot be read. Each export and import is recorded in the audit log.

## Import the key ring on a new server

Run `import-keys` on the new server's host before its service starts, after its configuration (`appsettings.json`)
is in place. It asks for the passphrase, writes the keys into the data directory and protects them as this machine
protects its own keys. Keys that are there already stay as they are.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup import-keys /var/lib/backdafuckup/backdafuckup-keys.bdfukeys
```

Windows, in a PowerShell started as administrator:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" import-keys C:\Temp\backdafuckup-keys.bdfukeys
```

Then start the service. If it was running, restart it. Delete the file from the server once the service runs.

The backups themselves need a second copy too: a [backup copy job](copy-jobs.md) into another repository, or
[tape](tape.md).

## Restore the server after a loss

With a catalog backup and the key ring's export: install a new server and bring both back, as described in
[Move the server to another machine](#move-the-server-to-another-machine).

With the repositories only:

1. Install a new backup server (see [Installation](installation.md)).
2. Add each repository again, under its path or its bucket's folder (see
   [Add a directory repository](repositories.md#add-a-directory-repository) and
   [S3 repositories](s3-repositories.md)). Its restore points are imported. An S3 repository can be added once the lost
   server's lease is older than ten minutes; before that, tick **Take it over from …** after the test.
3. Add the extents of scale-out repositories again (see [Limits](scale-out.md#limits)).
4. Rebuild the tape catalog from the tapes (see [Tape](tape.md)).
5. Set up sources, credentials, proxies, guest agents, jobs and users again.

With a catalog backup that is older than the repositories: restore it, then run
[Import restore points missing in the catalog](repositories.md#import-restore-points-missing-in-the-catalog) on every
repository to add the restore points made since.

## Update the server

The server tells you when a new version is published: **Version … available** in the top bar for administrators, and
**New versions** on **About** with the release notes (see [Updates](settings.md#updates)). It never installs anything
itself.

Before you update:
- Make sure no session runs: look at **Running now** on **Home**, or at **History**. A restart interrupts running
  backups and restores.
- Migrate or stop running instant recoveries if you can. Their VMs' disks pause while the service restarts and continue
  afterwards.
- Back up the catalog. The new version updates the catalog database when it first starts; to go back to the old version,
  you need that backup.

On Linux, with the new release in `~/backdafuckup-new`:

```bash
sudo systemctl stop backdafuckup
sudo mv /opt/backdafuckup /opt/backdafuckup.previous
sudo mkdir /opt/backdafuckup && sudo cp -r ~/backdafuckup-new/* /opt/backdafuckup/
sudo systemctl start backdafuckup
```

The configuration in `/etc/backdafuckup` and the data in `/var/lib/backdafuckup` stay as they are. If the release notes
name a changed systemd unit, install it, keep your `ReadWritePaths`, and run `sudo systemctl daemon-reload`.

On Windows, run the setup of the new release as administrator (see
[Install on Windows with the setup](installation.md#install-on-windows-with-the-setup)); it also updates a server
installed with `install-service.ps1`. Before it stops the service, it asks the running server what a restart would
interrupt:
- With running, queued or stopping sessions, it lists them; select **Check again** once they ended, or **Cancel**.
- Instant recoveries only pause: the setup lists their VMs and lets you **Update anyway**.

The setup keeps the installed version in `%ProgramFiles%\backdafuckup.previous`, replaces the program folder and waits up
to 3 minutes for the new version to answer. If it does not, the setup offers to put the previous version back. The
configuration and the data in `%ProgramData%\backdafuckup` stay as they are.

Unattended (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`), the setup updates only when nothing runs, or with `/FORCE`
anyway, and puts the previous version back by itself when the new one does not answer.

Without the setup, in a PowerShell started as administrator:

1. Stop the service: `Stop-Service backdafuckup`.
2. In the folder with the new build, run `.\install-service.ps1`.

The script copies the program into `%ProgramFiles%\backdafuckup`, registers the service again and starts it.

After the update:
- At its start the server updates the catalog database. It waits up to three minutes for the database to answer.
- **About** shows the version that runs.
- Backup proxies and guest agents update themselves; the server updates the agents in Kubernetes clusters. Tape agents
  are updated by hand (see [Tape](tape.md)).

## Move the server to another machine

Move to a machine with the same operating system, and install the same version of backdafuckup there.

1. On the old server, wait until no session runs. Then stop its service and disable it, so that it does not start
   again.
2. Back up the catalog (see [Back up the server](#back-up-the-server)), export the key ring (see
   [Export the key ring](#export-the-key-ring)), and copy `server-certificate.pfx`, `installation-id` and
   `appsettings.json`.
3. On the new machine, install PostgreSQL and backdafuckup as described in [Installation](installation.md), but do not
   start the service yet. On Windows, stop it after the installation.
4. Restore the catalog into the new, empty database:

   ```bash
   sudo -u postgres createdb -O backdafuckup backdafuckup
   sudo -u postgres pg_restore -d backdafuckup --no-owner --role=backdafuckup backdafuckup-catalog.dump
   ```

5. Put the copied files into the new data directory and the configuration directory. Check the connection string in
   `appsettings.json`. On Linux, give the files to the service user:
   `sudo chown -R backdafuckup:backdafuckup /var/lib/backdafuckup`. Then import the key ring (see
   [Import the key ring on a new server](#import-the-key-ring-on-a-new-server)).
6. Make the repositories available under the same paths as before: the same mount points (allowed in the service's
   `ReadWritePaths`, see [Prepare a volume on the backup server](repositories.md#prepare-a-volume-on-the-backup-server))
   or the same drive letters. The console cannot change a repository's path.
7. Give the new machine the old server's host name, and its address if you can, or point the old name to the new
   machine in DNS. Guest agents, proxies, Prometheus and browsers reach the server by that name. If the host name
   changes, the server issues its certificate again with the same key: agents and proxies keep trusting it, but give
   Prometheus the new certificate (see [Monitoring with Prometheus](monitoring.md)).
8. Start the service and sign in with your existing account.
9. Check that **Backup Infrastructure → Repositories** shows every repository online, and that **Backup Proxies** and
   **Guest Agents** show their machines online.

Without an export of the key ring, enter the stored passwords and secrets again after the move. On Windows, run the
PostgreSQL programs (`pg_dump.exe`, `createdb.exe`, `pg_restore.exe`) from the `bin` folder of your PostgreSQL
installation; on Linux they are on the path, as in the steps above.

> [!WARNING]
> Never run the old and the new server at the same time. Two servers must not write into the same repositories.

## Logs

- Linux: `/var/log/backdafuckup`, and the service's journal: `journalctl -u backdafuckup`.
- Windows: `%ProgramData%\backdafuckup\logs`.

The server writes one log file per day, and a new one when a file reaches 50 MB; it keeps the last 30. The audit log is
also written there as JSON lines, one event per line, for a log collector. Each session's own log is in **History**.
