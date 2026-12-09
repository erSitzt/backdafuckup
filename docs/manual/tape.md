---
audience: [administrator, operator, restore-operator]
group: back-up
order: 40
---
# Tape

backdafuckup writes copies of restore points to tape and brings them back. It drives tape libraries and standalone LTO
drives itself; no vendor driver or tool is needed.

![Tape: a library with two LTO drives, its slots with data and cleaning cartridges, and the tabs for media, pools, tape jobs and what is on tape](images/tape.png)

- Administrators add libraries, tape agents, media pools, keys and tape jobs.
- Operators run tape jobs, load, unload, import and export cartridges, take inventory and mark tapes.
- Restore operators bring copies back into a repository and restore VMs directly from tape.

You need a tape library or a standalone drive on SAS, Fibre Channel or iSCSI, attached to the backup server, to a Linux
host with a [tape agent](#libraries-on-another-host-tape-agents) or to a
[backup proxy](#libraries-on-a-backup-proxy), and cartridges with barcode labels. Everything on tape lives under
**Storage Hardware → Tape**.

## Attach the devices

- On Linux, the backup server's service runs in the group `tape` and needs no root. Log in to iSCSI targets with
  `iscsiadm` before you add the library.
- On Windows, the service sends the SCSI commands itself, through the device's driver or through the adapter. Log in to
  iSCSI targets with the Microsoft iSCSI initiator.
- Devices are known by their serial numbers. When a reboot or a new iSCSI login renumbers them, they are found again.
- A device can be open in one program only. Stop other tools that hold it (`mtx`, `tapeinfo`, other backup software).
  The error message then says that the device is open elsewhere.

## Libraries on another host: tape agents

A tape agent runs on a Linux host whose drives and changers the backup server cannot reach itself, for example a library
on SAS or Fibre Channel of another server. It forwards the SCSI commands; the library then works like one attached to
the server. The agent connects out to the server on TCP 9555, so no port has to be open on its host.

1. Set the server address under **Backup Infrastructure → Guest Agents**, section **Settings**.
2. Open **Storage Hardware → Tape** and the tab **Tape agents**.
3. Enter the **Name of a new agent**, for example its host name, and select **Add tape agent**.
4. The console shows the agent's settings file `agent.env` with its connect token. Select **Copy**. This is the only time
   it is shown.
5. Get the agent: download `backdafuckup-tape-agent-<version>-linux-x64.tar.gz` of the server's version from
   [GitHub](https://github.com/erSitzt/backdafuckup/releases) and unpack it into an empty folder
   (`tar -xzf backdafuckup-tape-agent-<version>-linux-x64.tar.gz`). Or build it from the backdafuckup source with
   `scripts/build-tape-agent.sh`. Either way you get one self-contained file and its systemd unit.
6. Install it on the host:

   ```sh
   useradd --system --no-create-home --shell /usr/sbin/nologin backdafuckup-tape
   install -D -m 755 backdafuckup-tape-agent /opt/backdafuckup-tape-agent/backdafuckup-tape-agent
   install -D -m 600 agent.env /etc/backdafuckup-tape-agent/agent.env
   install -m 644 backdafuckup-tape-agent.service /etc/systemd/system/
   systemctl daemon-reload && systemctl enable --now backdafuckup-tape-agent
   ```

   The service runs as its own user in the group `tape`. `backdafuckup-tape-agent devices` lists what it would report.
7. Add the library with the agent as its host (see [Add a library](#add-a-library)).

The tab **Tape agents** shows **Online** while an agent is connected. When it is gone, actions on its libraries fail
with a message that says since when and from where it was last seen; it reconnects by itself. **New connect token…** in
the agent's menu disconnects it until its `agent.env` has the new token.

Every SCSI command crosses the network to the agent. Update tape agents together with the server: newer agents keep the
drive streaming over the network.

## Libraries on a backup proxy

A library attached to a backup proxy (a physical server with Fibre Channel or SAS to the library, or a Linux proxy) is
served by the proxy itself; no tape agent is needed there. Tape is off on every proxy until you turn it on.

1. Open **Backup Infrastructure → Backup Proxies**.
2. Select the tape button of the proxy (**Tape on**) and confirm with **Tape on**. The proxy's row then says that tape
   is on, and whether its tape connection is up.
3. Add the library with the proxy as its host (see [Add a library](#add-a-library)).

The proxy opens no tape device until you scan it or a library uses it. A drive or changer that another program holds,
for example another backup product's tape service, cannot be used at the same time. Give backdafuckup its own drives and
changer (a library partition) on a machine that serves another product too. Tape cannot be turned off while libraries
use the proxy; remove them first.

An iSCSI library on a Linux proxy (a virtual tape library or an iSCSI bridge):
1. With tape on, select **iSCSI tape library** on the proxy's row.
2. Enter the **Portal**, for example `192.0.2.40`, and select **List targets**.
3. Select the library's changer and drives.
4. Select **Show commands**, check them, then select **Connect**. The proxy logs in and does so again at every boot.
5. Scan the proxy under **Add library**.

**Show disconnect** and **Disconnect** log out again; this is refused while the server uses tape devices of the proxy.
Let only this proxy's initiator log in to the library's targets. On a Windows proxy, connect the targets as favorites in
the iSCSI initiator instead.

When a proxy holds both the repository of a restore point and the library, a tape job lets the proxy write that restore
point's data to its drive itself, without passing the backup server. See [Backup proxies](proxies.md).

## Add a library

You need the Administrator role.

1. Open **Storage Hardware → Tape** and select **Add library**.
2. Choose the **Host**: this server, a tape agent or a proxy.
3. Select **Scan for devices**. The console lists the changers with their slots, mail slots and drives, and the
   standalone drives.
4. Choose the changer, or a standalone drive.
5. Check which drive sits in which drive element. **named by the changer** is certain. **guessed: check it** means the
   changer does not name its drives and they were assigned in serial order: correct the mapping if it is wrong.
6. Enter a **Name** and select **Add**. The first inventory runs at once.

A standalone drive is added the same way, without a changer. You put its cartridges in and take them out by hand; see
[Standalone drives](#standalone-drives).

## Work with a library

The tab **Libraries & drives** shows each library with its drives, its slots and its mail slots. The actions below need
the Operator role. Each one runs as a [session](glossary.md#session) with a log (**History**, type **Tape library**);
the message after you start one has **Show session**.

- **Inventory** reads where every cartridge is, in seconds.
- **Scan every element (after the door was open)** in the library's menu (**⋮**) lets the robot check every slot first.
  It takes minutes on a large library.
- To load a cartridge, select its tile and then **Load into** a drive. A cartridge that is in that drive goes back to its
  slot first. The session waits until the drive is ready.
- **Unload** rewinds and ejects the cartridge and puts it back into its home slot (the slot it came from).
- **Export to a mail slot** moves a cartridge into a free mail slot, to take it out of the library.
- **Import from the mail slots** moves every cartridge from the mail slots into a slot, its home slot if that is free.
  The mail slots are looked into every 30 seconds; the library then says how many cartridges wait there, with
  **Import**.

> [!NOTE]
> A new LTO-9 cartridge is calibrated on its first load. That takes up to 2 hours. Cleaning cartridges are not loaded
> for data.

A drive and the robot serve one action at a time; others wait in order. The drive's state shows **Busy** with who holds
it and who waits, otherwise **Loaded** or **Empty**.

In the library's menu, the Administrator can **Rename** the library or **Remove from the console**. Removing changes
nothing on the tapes; the cartridges stay known and the library can be added again.

## Cartridges

The tab **Media** lists every cartridge. Narrow it by **Barcode**, by **Library**, or to **Slots**, **Drives**,
**Mail slots** or **Offline** (not in the library at the last inventory).

- Cartridges are known by their barcode. Until a cartridge has been in a drive, its kind comes from the barcode:
  `CLN…` and `…CU` are cleaning cartridges, LTO media ids `LT` to `LZ` are [WORM](glossary.md#worm). After a load, the
  cartridge's memory decides.
- Below the kind, the list shows the state: the pool and number in its set with **appendable** or **full**, **expired**,
  **not read yet**, or **other data** (not backdafuckup's, or a set that is still kept).
- A cartridge without a readable barcode label is moved but not tracked; the inventory names its slot.

The cartridge's menu (**⋮**) offers, with the Operator role:
- **Load into a free drive**, **Unload** and **Export to a mail slot**;
- **Read its label**: loads the cartridge and reads which pool and set it belongs to;
- **Mark free…**: the next run that needs a tape writes over everything on it. Type its barcode to confirm;
- **Mark damaged…**: it is never written to again; copies on it may not come back.

## Media pools and sets

A [media pool](glossary.md#media-pool) is the tapes of one library used for one purpose. Copies go into the pool's open
[media set](glossary.md#media-set). Chunks are written once per set, so a restore needs tapes of one set only.

To add a pool (Administrator role):

1. Open the tab **Media pools** and select **Add media pool**.
2. Enter a **Name** and choose the **Library**.
3. **New set:** when a new set starts and the old one closes: **every run**, **daily**, **weekly (recommended)**,
   **monthly** or **never (one growing set)**. Weeks begin on Monday. **Time zone** (an IANA name such as
   `Europe/Berlin`) says when a day, week or month begins.
4. **Keep a set for:** the days a closed set is kept. Empty: for ever.
5. **Encryption:** **none**, **by the server (passphrase key)** or **by the drive (LTO, key from the passphrase key)**,
   and the **Key** (see [Encryption and keys](#encryption-and-keys)).
6. **Take tapes out:** **never**, **when their set closes** or **after every run**. Tapes go into the mail slots, to be
   stored elsewhere.
7. Turn on **WORM tapes only** if the pool must take only WORM cartridges.
8. Leave the **Block size** at **256 KiB (recommended)**. It reads back on every host and through iSCSI.
9. Select **Save**.

How a pool uses its tapes:
- A run appends to the set's last tape while it has room. Then it takes an expired tape of the pool, a free one, a blank
  one, or one that has not been read yet. New tapes are labeled on first use.
- A tape with other data (not backdafuckup's, or another pool's set that is still kept) is never written to.
- A closed set expires when its days are over. Its tapes are labeled again when the pool needs tapes. WORM tapes are
  never reused.
- When a tape of an expired set is labeled again or marked free, the copies that needed it leave the catalog and the
  tab **On tape**.
- A file is started only where it fits before the end of the tape. A copy that reaches the end goes on on the next tape.

**Start a new set with the next run** in the pool's menu (Operator role) closes the open set now. The closed set is kept
for the pool's retention.

## Encryption and keys

- By the server: backdafuckup encrypts every record (AES-256). Tape labels and file headers stay readable; names and
  contents do not.
- By the drive: the LTO drive encrypts, with the key that backdafuckup gives it. Set the library to
  application-managed encryption.

A key comes from a passphrase, which is never stored. The server keeps only the key derived from it and shows its
fingerprint. Every set gets its own key from it, and every tape's label names the fingerprint.

To create a key (Administrator role):

1. Open the tab **Media pools**. Under **Keys**, choose **New key**.
2. Enter a **Key name**, the passphrase under **Passphrase** and again under **Again**.
3. Select **Create key**.
4. Select **Key file (once)** and keep the file apart from the tapes. The console offers it only once.

> [!WARNING]
> Without the passphrase or the key file, encrypted tapes cannot be read, not even by backdafuckup. Keep both safe and
> away from the tapes.

To read tapes of another server, or after a lost database, choose
**Existing key (tapes of another server, or after a lost database)**. Paste the key file's content, or enter the
passphrase, and select **Add key**. A passphrase works only after the tapes' labels have been read here (with
**Read its label** or a catalog rebuild), because the label says how the key was made.

A key cannot be removed while a pool or a kept set uses it.

## Tape jobs

A tape job copies restore points of backup jobs into a media pool. You need the Administrator role to create one.

1. Open the tab **Tape jobs** and select **Add tape job**.
2. Enter a **Name** and choose the **Media pool**.
3. **What:** **the newest restore point per VM (recommended)**, which copies each VM's newest restore point that the open
   set does not have yet, or **every new restore point**.
4. **From backup jobs:** the jobs whose restore points are copied.
5. When it runs: **Run after** a backup job, a **Schedule** (**daily** or **weekly**, with the time in its **Time
   zone** and for weekly the days under **On**), or both. With **none (on demand, or after a job)**, it runs only after a job or by hand.
6. Leave **Enabled** on and select **Save**.

To run a tape job now, select **Run now** on the tab **Tape jobs**, or the play button in the list **Tape jobs** on
**Backup Jobs**. You need the Operator role.

A tape job also copies the SQL Server log and full backups of every VM whose restore points are in the set, from the
oldest of those restore points on. Each run adds the newer ones, so a point-in-time restore from tape reaches up to the
last run.

The session shows each restore point as a task; its progress is the share of its new data written. The log names each
tape, its number in the set and how much was new. The set's catalog is written to tape at the end of every run and
before every tape change.

## Bring a copy back

You need the Restore operator role. The tab **On tape** lists every copy with its VM, its restore point, the tapes it is
on and its set.

1. Select **Bring back…** on the copy.
2. Choose the repository under **Into repository**.
3. Select **Bring back**.

The copy becomes a restore point of its own, "Imported from tape", that belongs to no job, so job retention never deletes
it. Restore from it like from any other restore point (see [Restore](restore.md)). The VM's SQL Server backups on tape
from that restore point on come back with it, for point-in-time restores.

- The tapes it needs must be in the library. Tapes marked **(offline)** must be imported first.
- The repository must use the same block size as the repository the backup came from; the console says so if not.
- The session's task shows how much of the copy has been read.

## Restore a VM directly from tape

**Restore VM…** on a VM's copy in the tab **On tape** opens the restore wizard for that copy (see
[Restore an entire VM](restore-vm.md)). You need the global Restore operator role.

The server reads only that restore point's data from tape into a cache on its own disk, frees the drive, and then
restores the VM from the cache, as from a repository. The cache needs the copy's size plus 5 %; with less free space the
session fails at once and says so. The cache is deleted at the end.

Nothing is added to a repository. To keep the restore point, or for Kubernetes namespaces, bring the copy back instead.

## Standalone drives

A media pool can use a standalone drive. Tape jobs and restores then ask a person for each cartridge.

- The request shows at the top of every page of the console (**Tape:** and what to insert) and in the session's log,
  until the right cartridge is in the drive. **Show session** opens the session.
- For writing, the session asks for the set's last tape by name while it has room, otherwise for a blank, free or
  expired cartridge. A cartridge that does not fit is ejected, and the request says why.
- A new tape gets a name made of the pool, the set and its number in the set. The log says to write it on the
  cartridge; do that.
- When a tape is full, or the run ends, the drive ejects it. Take it out.
- Bringing a copy back asks for each tape it needs by name, in order. A wrong one is ejected and named.

A session that waits too long fails. How long it waits is in the [configuration reference](configuration.md).

## Rebuild the catalog after a lost database

The tapes describe themselves. A new server, or one whose database was restored from an older state, gets its tape
catalog back from them. You need the Administrator role for the keys and the library, and the Operator role for the
rebuild.

1. Keys first: for encrypted sets, add each key under **Existing key**, with its key file. With only the passphrase,
   run the rebuild once (it reads the labels), add the key, then rebuild again.
2. Add the library again with **Add library** and put the tapes in; the inventory finds them.
3. In the library's menu (**⋮**), select
   **Rebuild the catalog from the tapes (lost database, tapes of another server)**. A session reads the label of every
   tape the catalog does not know, then each unknown set's newest catalog and the copies written after it.

What comes back: the pool (created with default rules if it is gone: check when it starts new sets and how long it keeps
them), the set (closed, kept for the pool's retention from now on), its tapes (those not in the library as offline) and
its copies on the tab **On tape**. Tape jobs are not on tape: create them again.

A set whose last tape is not in the library comes back as far as the tapes there know it; import the others and rebuild
again. A set encrypted with a key this server does not have is named in the log with the key's fingerprint. For a
standalone drive, read the tapes with `bdfu-tape-recover`.

The rebuild reads only tapes the catalog does not know. A tape it has as blank, free or of a set it knows, but that was
written since (by another server, or after the state the database came back from), is not read again: select
**Read its label** in that cartridge's menu first, then rebuild.

## Read tapes without the server: bdfu-tape-recover

`bdfu-tape-recover` reads backdafuckup tapes with nothing but a drive, and a changer if there is one. Use it when the
backup server is gone, or for a standalone drive. Every release has it as one file for Linux
(`bdfu-tape-recover-<version>-linux-x64`, made executable with `chmod +x`) and one for Windows
(`bdfu-tape-recover-<version>-win-x64.exe`); the examples call it `bdfu-tape-recover`. You can also build both from the
backdafuckup source with `scripts/build-tape-recover.sh`.

```sh
bdfu-tape-recover devices
bdfu-tape-recover catalog --barcode BDF002L9 --passphrase-file pass.txt
bdfu-tape-recover restore --copy 01a1e649 --barcode BDF002L9 --key-file key.json --to-repository /mnt/restore/repo
bdfu-tape-recover restore --copy 01a1e649 --to-images /mnt/restore/images
```

- `devices` lists the drives and changers, `inventory` the changer's slots, `catalog` the set's tapes and copies.
- Give `catalog` the set's highest tape: it holds the catalog of the whole set.
- `restore` loads the tapes it needs with the changer, or asks for each one by name. It writes a copy into a repository
  directory, or its disks as raw images.
- For encrypted sets it takes the key file (`--key-file`), a passphrase file (`--passphrase-file`), the environment
  variable `BDFU_TAPE_PASSPHRASE` or a prompt, and checks the key against the fingerprint on the tape.
- Add a repository directory it wrote in the console like any other repository; its restore points come with it (see
  [Repositories](repositories.md)).
