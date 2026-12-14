---
audience: [administrator]
group: back-up
order: 10
---
# XCP-ng and XenServer pools

Connect an XCP-ng or XenServer pool so that backdafuckup can back up its VMs and restore VMs into it. You need the
Administrator role to add or remove a pool; an operator can rescan it.

The pool needs:
- XCP-ng 8.3 or XenServer 8.
- An account for the connection: `root`, or another pool administrator. With role-based access control in the pool, an
  account with the role Pool Admin or Pool Operator works. A read-only account is not enough: backups create snapshots,
  turn on change tracking and read the disks. See [Accounts and permissions](permissions.md).
- A pool network with the NBD purpose that the backup server reaches, see
  [Enable NBD on a pool network](#enable-nbd-on-a-pool-network). Without it, backups fall back to the slower HTTP export.
- A network path from the backup server to every host: TCP 443, and TCP 10809 on the NBD network. The backup server also
  needs DNS for the hosts' names. All ports are listed in [Requirements and network ports](requirements.md).

## Add an XCP-ng pool

1. Open **Sources → Virtualization** and select **Add pool, vCenter or Hyper-V**.
2. Keep **XCP-ng / XenServer pool** selected.
3. Enter the **Host name or IP address** of any host of the pool, for example `xcp-host-1.example.com`. Keep **Port** 443.
4. Select **Next**. backdafuckup connects and shows the host's certificate.
5. Compare the **Public key SHA-256** with the one on the host. On the host's console, run:

   ```bash
   openssl x509 -in /etc/xensource/xapi-ssl.pem -noout -pubkey | openssl pkey -pubin -outform der | sha256sum
   ```

6. If both match, select **Trust certificate**.
7. Check the **Display name**. It is the name the pool has in lists, jobs and sessions; the address is suggested.
8. Enter the **User name** and the **Password**. The user name is `root` unless you change it.
9. Leave **Allow unencrypted NBD on networks with the purpose insecure_nbd** off, unless the pool is an isolated test lab
   whose NBD network has no encryption.
10. Select **Connect and add**.

If the address you entered is a pool member and not the pool master, backdafuckup shows the master's certificate next.
Check it the same way and select **Trust certificate**; the pool is then added. The certificates of the other hosts
come from the master, so you confirm only one or two.

The pool appears under **Sources → Virtualization** with its product, version and master. Expand it to see the trusted
certificates of its hosts. If the connection fails later, the pool shows an error with the reason.

> [!NOTE]
> The display name must be unique, and each pool can be added only once. A second try with another host of the same
> pool says that the pool is already registered.

## Rescan a pool

You need the Operator role.

backdafuckup reads the pool's VMs, hosts, storage and networks when you add it. After you create VMs or change the pool,
expand the pool under **Sources → Virtualization** and select **Rescan**. The job editor and **Sources → Inventory**
then show the current state.

## Change the account

When the password of the pool's user changes, or the pool should use another user:

1. Open **Sources → Virtualization** and expand the pool.
2. Select **Change account**, enter the **User** and its **Password**, and select **Sign in and save**.

The server signs in with the new account first. It keeps the account only when it reaches the same pool; otherwise it
says which pool the account reaches. Jobs, restore points and the trusted host certificates stay.

## Remove a pool

You need the Administrator role.

1. Open **Sources → Virtualization** and expand the pool.
2. Select **Remove** and confirm with **Remove**.

The restore points of its VMs stay available for restores. A pool that backup jobs still use cannot be removed: first
[delete those jobs](backup-jobs.md#delete-a-job).

## Enable NBD on a pool network

Backups read VM disks fastest over [NBD](glossary.md#nbd): several connections per disk, encrypted with TLS, and for
incremental backups only the changed blocks. Give one pool network the NBD purpose. Run this on a host of the pool, as
`root`:

```bash
xe network-list                                    # find the network's UUID
xe network-param-add param-name=purpose param-key=nbd uuid=<network-uuid>
```

The backup server must reach the hosts' addresses on that network on TCP 10809. **Sources → Inventory** shows the result:
on the pool's **Networks** tab, the **NBD** column says `tls` for a network with the NBD purpose.

The purpose `insecure_nbd` (NBD without TLS) is meant for isolated test labs only. For such a pool, tick **Allow
unencrypted NBD on networks with the purpose insecure_nbd** when you add it; **Sources → Inventory** shows the network
as `insecure`.

### If NBD connections fail

When NBD connections time out ("no answer to the TCP connection"), the packets are dropped on the way, or the hosts'
answers never come back. Check two things:
- The firewall: a firewall between the backup server and the hosts, or the hosts' own firewall, may block TCP 10809.
- The route back: the hosts' interfaces in the NBD network need a route back to the backup server. Either that network
  has a gateway, or the backup server has an address in the same subnet. An NBD network without a gateway, to which the
  backup server is not connected directly, accepts no connections from outside.

When NBD connections fail with "Connection refused", run these commands on a host. They show which network has the NBD
purpose, which address each host has on it, and whether the NBD service listens:

```bash
xe network-list params=uuid,name-label,purpose
xe pif-list params=host-name-label,network-name-label,IP
systemctl status xapi-nbd
ss -ltnp | grep 10809
```

The session log of a backup names every NBD connection attempt with address, port, host, network, duration and error,
and says why a backup used the HTTP export instead.

## Disk transport

Each backup job chooses how it reads the disks: **Disk transport** in the section **Transport and performance** of the
job (see [Transport and performance](backup-jobs.md#transport-and-performance)).

| Setting | What it does |
|---|---|
| **Automatic (NBD, otherwise HTTP export)** | NBD if the pool offers a reachable NBD network, otherwise the HTTP export, with a warning in the session log. The default. |
| **NBD only** | The VM fails if NBD cannot be used. |
| **HTTP export only** | Always the HTTP export. |

The HTTP export needs no network setup: it reads over the hosts' HTTPS port 443. But it uses one stream per disk, and it
transfers the whole allocated disk on every backup, incremental ones too. The repository still stores only new data.

XCP-ng accepts at most 16 NBD connections at a time. Keep **VMs in parallel** × **Disks per VM in parallel** ×
**NBD connections per disk** of the jobs that run together at 16 or below.

## VM snapshots

backdafuckup backs up a VM from a snapshot, which it deletes when the disks are read. A few things in the pool decide
how long a snapshot takes and whether it can be taken at all.

### One snapshot per storage at a time

VMs on the same storage repository are snapshotted one after another; on shared LVM storage XCP-ng handles snapshots one
by one anyway. The wait happens before the guest is frozen and shows in the session log ("Waited 12.3 s for the
snapshot of another VM on 'storage'"). Reading the disks still runs in parallel. You can turn this off in the
[configuration reference](configuration.md).

### Leave disks out of backups

A disk with `[NOBAK]` in its name is not snapshotted and not backed up. Use it for scratch disks or the cloud-init
configuration drive. Xen Orchestra uses the same marker.

A restore of the VM creates such a disk again, empty and of the same size: on the storage you choose for it, otherwise
at its original place, otherwise next to the first restored disk. A snapshot with memory takes such a disk as well, and
so does a pool whose XAPI cannot leave disks out of a snapshot: the disk is not read, and its snapshot is deleted.

You can also leave disks out in a job, for one VM, without renaming them: see
[Settings per VM](backup-jobs.md#settings-per-vm).

### Free space on the storage

Before the snapshot, every storage of the VM must have at least 5 % free space. A snapshot takes space until it is
deleted, and a full storage stops the running VMs on it. If a storage has less, the VM fails with the storage's name, its
free space and the limit; nothing is snapshotted and the guest is not frozen. The session log shows the free space at
every snapshot. The limit is set in the [configuration reference](configuration.md).

### Snapshots with memory

The switch **With memory** in the VM list of a job takes a snapshot with the VM's RAM. XCP-ng pauses the VM, writes its
RAM to a memory image, captures all its disks and resumes it. What you get:
- The disks match each other, and the restore point holds the RAM (chip **RAM**).
- A restore can resume the VM where it was, or boot it like after a power failure of the whole VM.

What it costs:
- The VM pauses while its RAM is written and every disk is captured. The session log names the pause.
- During the backup the memory image takes RAM-sized space on the suspend storage (checked like the free space above).
- Every restore point holds the compressed RAM image, which is read in full each time.

The memory image goes to the VM's suspend storage, else the pool's, else that of the host the VM runs on, which is often
its slow local disk. Give the VM or the pool a fast shared storage as suspend storage:

```bash
xe vm-param-set uuid=<vm-uuid> suspend-SR-uuid=<sr-uuid>
xe pool-param-set uuid=<pool-uuid> suspend-image-SR=<sr-uuid>
```

The session log says when the image goes to a local storage.

> [!WARNING]
> The guest's clock stops during the pause, and Windows does not always set it again afterwards. A domain member that is
> more than 5 minutes off can no longer log on to the domain. Give such VMs a working time source (the domain hierarchy
> or NTP) and keep the pause short.

Limits:
- Disks marked `[NOBAK]` are captured too. They are not backed up, and their snapshots are deleted.
- These VMs get no guest processing, so their restore points have no SQL Server or Active Directory details.
- A VM that is not running gets a normal snapshot.

### VMs with several disks

XCP-ng captures the disks of a VM one after another, each paused on its own, so they are captured seconds apart. Unless
the guest held its writes for the whole snapshot ([application-consistent](glossary.md#application-consistent)), such
a restore point is not consistent across its disks. Data that spans disks may not match after a restore, for example a
database and its log on two disks, or a volume over several disks.

The restore point then says "The N disks were captured one after another over X s" and counts as crash-consistent with a
warning; the session result does not change. For such VMs, turn on guest processing (see
[Guest agents](guest-agents.md)) or use a snapshot with memory.

## Changed block tracking (CBT)

backdafuckup turns on [CBT](glossary.md#cbt) on every disk it backs up. With it, incremental backups over NBD read only
the blocks that changed. Incremental backups need no setting.

- While CBT is on, a disk cannot be moved to other storage while its VM runs (storage live migration).
- After a host crash, the tracking of a disk can be reset. The next backup then reads that disk in full.
- A migration of a VM can reset its tracking too, also within the pool and on the same storage, for example when a
  rolling pool update evacuates the hosts. The next backup reads the VM's disks in full, with a warning. The backups
  after it are incremental again.
- Another backup product that uses CBT on the same disks does not break the chain: each product keeps its own tracking.

> [!TIP]
> Plan for one full read of the migrated VMs after each host update. With NBD, that run takes as long as a full backup.
> With the HTTP export the time stays the same, since every backup reads the whole allocated disk anyway.

When the chain of a VM breaks, the session log says why. For each disk it shows XCP-ng's answer and the state of the
tracking data. Once per VM it lists what XCP-ng recorded since the previous backup: the VM's migrations (from which host
to which, and when) and the hosts' restarts. For example:

```
Changed block tracking of app01: since the previous backup's snapshot (2026-11-06 15:01 UTC) XAPI recorded:
host xcp-host-1 was restarted at 2026-11-07 08:50 UTC; app01 was migrated from host xcp-host-2 to host xcp-host-1 at 2026-11-07 08:55 UTC; …
```

When XCP-ng recorded neither, the line says so and names the other causes: the disk moved to another storage, or CBT
was turned off and on again. XCP-ng keeps only a limited number of messages, so on a busy pool older migrations may be
missing.

## Restores into the pool

A restore writes each disk over HTTPS (port 443) to the pool master, or for local storage to the host that has the
storage. Only the parts of a disk that hold data are sent; empty regions are neither sent nor written. The session log
names the target host and how much is sent. If a host rejects the upload, the
[configuration reference](configuration.md) has a setting that sends every byte of the disk instead.

A VM's [UEFI variables](glossary.md#uefi-variables) are part of its configuration in every restore point, and a restore
or instant recovery brings them back. The contents of a vTPM are not backed up. A VM without UEFI variables of its own,
such as a computer restored as a VM, starts with the pool's UEFI certificates; if their db lacks the certificate its
boot manager needs, Secure Boot goes off with a warning (see
[Secure Boot, UEFI variables and vTPM](restore-vm.md#secure-boot-uefi-variables-and-vtpm)).

How to restore a VM: [Restore an entire VM](restore-vm.md) and [Instant recovery](instant-recovery.md).
