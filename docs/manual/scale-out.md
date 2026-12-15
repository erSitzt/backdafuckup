---
audience: [administrator]
group: administration
order: 14
---
# Scale-out repositories

A [scale-out repository](glossary.md#scale-out-repository) joins several directory repositories on different volumes
into one. Each of them is an [extent](glossary.md#extent). Jobs write into the scale-out repository, and it decides on
which extent each backup goes. When the volumes fill up, you add an extent instead of moving jobs to a new repository.

This chapter is for administrators. You need the Administrator role for every change; everyone with a global role sees
the scale-out repository and its chains.

## How a scale-out repository places backups

- A [chain](glossary.md#chain) is one job's restore points of one VM or Kubernetes namespace, together with that VM's
  SQL Server backups. A chain lives on one extent: an incremental backup reuses the data of the restore point before it,
  and data is deduplicated only within one extent.
- New chains go to the active extent with the most room: its free space, minus what running backups are expected to
  write, minus the share **Keep free for new chains**. When two extents are within 2 % of each other, the one with fewer
  running backups wins.
- Existing chains stay on their extent until you move them, or a rebalance moves them.
- Restore points keep their identity wherever they move. Restores, verify, tape jobs and file restores read each
  restore point from the extent it is on.

Rules for extents:
- All extents of a scale-out repository have the same block size.
- Two extents on the same volume are refused; their free space would count twice.
- Extents are directories on the backup server or on backup proxies, mixed as you like (for example one extent per
  proxy, each on its own LUN). An S3 repository cannot be an extent.

## Make a repository a scale-out repository

Start from an existing directory repository. It becomes the first extent and keeps its restore points; its jobs write
into the scale-out repository from then on.

1. Open **Backup Infrastructure → Repositories**.
2. Open the repository's menu (**⋮**) and select **Add extent (makes it a scale-out repository)…**.
3. **Name of the scale-out repository:** the name jobs show from now on. The repository itself keeps its name as an
   extent.
4. **Name of the new extent:** a name for the second extent.
5. **On:** **this backup server**, or a backup proxy that can hold repositories.
6. **Path** (or **Path on the proxy**): a directory on another volume, one that no other extent uses. A proxy's repository disks show as chips below the field.
7. Select **Add extent**.

The scale-out repository appears under **Scale-out** on the Repositories page, with a bar per extent.

## Add an extent

1. Open the scale-out repository: select its name under **Scale-out**, or open its menu (**⋮**) and select **Open:
   chains, rebalance, settings**.
2. Select **Add extent**.
3. **Name**, **On** and **Path**, as above.
4. Select **Add**.

New chains can go to the new extent at once. Existing chains stay where they are until you move them or rebalance. If
the directory already holds a repository with the same block size, it is imported as the extent, with its restore
points.

An [encrypted](repositories.md#encryption) repository makes an encrypted scale-out repository: every new extent is
encrypted with the same key, each with a key of its own derived from it. A directory that holds a repository with
another key, or without encryption, is refused: extents do not mix.

## The scale-out page

The page of a scale-out repository has four tabs:
- **Contents:** its backups by job and object, as for every repository (see
  [Open a repository](repositories.md#open-a-repository)); **on …** names the extents an object's data is on. From
  here you delete whole backups (see
  [Delete backups from a repository](repositories.md#delete-backups-from-a-repository)).
- **Extents:** each extent with its state, free space, chains and restore points, and its menu (**⋮**).
- **Chains:** each chain with its job, the extent its new data goes to (and why), and how much of it lies on which
  extent. Type in the filter to find a VM, namespace or job.
- **Settings:** where new chains go, and the automatic rebalance (see [Settings](#settings)).

The page refreshes by itself every few seconds.

## Extent states

| Extent | New chains | Next backup of a chain on it | Restores from it |
|---|---|---|---|
| Active | yes | an incremental there | yes |
| Sealed | no | a new full backup on another extent; the older restore points stay until retention removes them | yes |
| Evacuating | no | an incremental there, until its chain is moved | yes |
| Maintenance | no | a new full backup on another extent, or the VM is skipped (see [Settings](#settings)) | no |
| Offline (directory unreachable, or its proxy not connected) | no | as in maintenance | no |

SQL Server log backups of a VM whose chain is on an extent in maintenance or offline go to another extent for that run.

## Seal, maintain or evacuate an extent

Open the extent's menu (**⋮**) on the **Extents** tab.

- **Seal (no new data):** the extent takes no new chains, and its chains start anew on another extent with their next
  backup. Use it for a volume that should not grow any more. **Unseal** lets it take new chains again.
- **Maintenance…:** closes the extent for work on its volume. Select **Start maintenance**. Nothing is read or written
  there until you end it; it closes once the restores, file browsers and backups that use it now have finished. **End
  maintenance** opens it again.
- **Evacuate (move all chains away)…:** moves every chain to the other active extents with the most room. Select
  **Evacuate**. Restore points without a job (brought back from tape, or of deleted jobs) move one by one. When the
  extent is empty, it stays sealed and can be removed. **Stop evacuating (stays sealed)** stops it.
- **Remove unreferenced data now:** frees the space of deleted restore points on this extent at once.

## Remove an extent

Only an empty extent can be removed: evacuate it first.

1. Open the extent's menu (**⋮**) and select **Remove extent (only when empty)**.
2. Select **Remove**.

The directory stays on its volume. The console refuses while the extent holds restore points or SQL Server backups,
while chains are placed on it, while a move between extents runs or its copies are not cleaned up yet, and when it is the
last extent of its scale-out repository.

## Remove a scale-out repository

The scale-out repository goes with all its extents at once. Their restore points leave the console; the data stays on
the extents' volumes.

1. Change or delete the backup jobs and copy jobs that write into it.
2. Open the scale-out repository's menu (**⋮**) and select **Remove from the console (data is kept)**, then **Remove**.

The console refuses while a move between extents runs and while file browsers are open on its restore points. Each
extent's directory can be added again later as a repository of its own, which imports its restore points.

## Move a chain

1. Open the **Chains** tab.
2. Open the chain's menu (**⋮**) and select **Move to** and the target extent. A chain that lies on several extents
   offers to move its part on one of them.
3. Select **Move**. The console opens the session; it shows in **History** as **Move between extents**.

What happens:
1. Measuring: the move first measures what the target lacks: every piece of data of the chain, also what it shares
   with other chains. A chain with little new data of its own can still need many GB. A move that would leave the target
   below **Keep free for new chains** is refused with both numbers.
2. Copying: the restore points are copied, oldest first, while backups and restores go on. Only data the target does
   not have yet is copied, and each piece is checked. The chain's SQL Server backups follow.
3. Switching: the move waits for a running backup of the chain (up to **Wait for its backup (min)**), copies what that
   backup wrote, and switches all restore points to the target at once. The chain's next backup is an incremental on the
   target.
4. Cleaning up: the copies on the source are deleted once nobody reads them. An open file browser or a published
   database keeps its copy until it is closed. The next cleanup then frees about the chain's own data on the source;
   data shared with other chains stays.

An interrupted move (for example by a restart of the service) leaves its copies for the next move of the chain. Nothing
is lost or counted twice.

## Rebalance the extents

1. On the scale-out page, select **Rebalance…**.
2. Read the plan: each extent's free space now and after, and which chain moves from where to where, with its size.
3. Select the **Move** button, which names the number of chains and their size. Or select **Close** to leave it.

A rebalance moves chains from the fullest active extent to the one with the most room until the extents are within the
limits. It leaves alone chains that are backing up, that moved recently (**Rest after a move (days)**), or that are due
within the hour.

To rebalance on its own, turn on the automatic rebalance in **Settings**.

## Settings

Open the **Settings** tab, change the values and select **Save**.

| Setting | What it does | Default |
|---|---|---|
| **Keep free for new chains (%)** | New chains go only to extents with at least this share free. Moves keep it free too. | 5 |
| **Chain on an extent in maintenance or offline: new full on another extent** | What the next backup of such a chain does. | on |
| **Move chains by itself in the window when an extent runs low or the extents are too unequal** | Automatic rebalance. | off |
| **Window from (HH:mm)**, **to (HH:mm)** (the next day if earlier), **Time zone** and the days | When the automatic rebalance may run. A run that reaches the end of the window pauses and continues in the next one. | 22:00 to 06:00 UTC, every day |
| **Low free space (%)** | An active extent with less free space starts an automatic rebalance. | 10 |
| **Imbalance (% points)** | When the extents' use differs by more percentage points, an automatic rebalance starts. | 15 |
| **At most per run (GiB)** | Caps an automatic rebalance run. 0: no limit. | 0 |
| **Rest after a move (days)** | A moved chain does not move again before this. | 7 |
| **Move at most (MB/s)** | Keeps moves from slowing down backups on the same disks. 0: no limit. | 0 |
| **Wait for its backup (min)** | How long the switch of a move waits for a running backup of the chain; then the chain waits for its next run. | 360 |

## Move a repository to a new volume

A scale-out repository also moves a repository to a new volume while its jobs keep running:

1. Make the repository a scale-out repository, with a directory on the new volume as the new extent (see
   [Make a repository a scale-out repository](#make-a-repository-a-scale-out-repository)).
2. Evacuate the old extent: its menu (**⋮**), **Evacuate (move all chains away)…**.
3. When it is empty, remove it: **Remove extent (only when empty)**.

The jobs keep the scale-out repository as their target, and the restore points keep their identity.

## Limits

- Data is deduplicated within an extent, not across extents. VMs that share much data, such as clones of one template,
  deduplicate best on one extent.
- Moves to and from an extent on a proxy go through the backup server.
- After the backup server's database was lost, add the first extent's directory as a repository again (see
  [Add a directory repository](repositories.md#add-a-directory-repository)). Make it a scale-out repository with the
  second extent's directory, then add the other extents. Each directory is imported with its restore points.
