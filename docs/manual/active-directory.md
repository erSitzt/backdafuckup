---
audience: [restore-operator]
group: restore
order: 60
---
# Active Directory

This chapter is for restore operators who bring back single users, groups, computers, OUs, group policies and DNS
records from the backup of a domain controller, without restoring the VM. You compare the backup with the live
directory, see what was deleted or changed, and restore exactly that.

You need:
- the Restore operator role, or Restore operator on an object group that holds both the backed-up domain controller and
  the live one you open the backup on;
- a restore point of a domain controller with the chip **AD** (backed up with guest processing);
- a domain controller of the same domain with the backdafuckup agent, online, with the AD DS tools installed, and with
  the same Windows version as the backed-up one or a newer one;
- a domain admin of the domain (member of Domain Admins or Enterprise Admins) as a Windows credential under
  **Administration → Credentials**.

## Back up domain controllers

This is for administrators who set up the backup jobs.

- Back up domain controllers with guest processing and the method **VSS for every VM**. With the SQL Server snapshot
  method the directory is only crash-consistent, and the session warns.
- Before each snapshot, the agent makes a consistent copy of the directory with Windows' own tools, so the restore point
  holds a clean directory and Active Directory records the backup. This needs free space on the system volume for one
  more copy of the directory database plus 1 GiB; without it the backup goes on without the copy, with a warning.
- A domain controller gets a full VSS backup; all other VMs get copy-only backups.
- A domain controller with SQL Server databases in a job with SQL Server log backups stays copy-only, with a warning.
  Back such a VM up in a job without log backups.

The restore point then carries the chip **AD**. The filter **Contains → Active Directory** on **Restore → Backups &
Restore** finds all of them.

## Open the directory of a backup

1. [Find the restore point](restore.md#find-a-restore-point) of the domain controller and select **Restore**.
2. Select **Active Directory objects**. The page **Active Directory Objects** opens.
3. Choose the **Domain controller** to open the backup on. The best choice is the one marked "the backup is from this
   DC". Domain controllers that cannot be used say why.
4. Choose the **Windows account of the domain**: a domain admin.
5. Select **Open**.

The page shows the progress while the backup's directory database is copied to that domain controller and opened there.
When it is ready, the top of the page names the domain controller and shows whether the Recycle Bin is on. The tabs
**Objects** and **Group policies** list what is in the backup.

What you should know:
- The copy goes into a folder on the domain controller that only SYSTEM and Administrators can open. It needs free space
  for the database and its logs plus 10 %, at least 1 GiB more.
- The copy is served read-only on four free ports from 50000. It answers only to Domain Admins and Enterprise Admins.
  If other machines could reach the domain controller on 50000–50999, block these ports in its Windows Firewall.
- A domain controller with a VM generation id cannot open the backup of a domain controller without one. Choose the
  domain controller the backup is from.
- The directory stays open when you leave the page. Opening the page again for the same restore point continues it.
- Only a few directories can be open at the same time.

> [!WARNING]
> The copy holds every password hash of the domain. Close it when you are done (see
> [Close the directory](#close-the-directory)).

## Find objects

The tab **Objects** first lists what was deleted or is gone since the backup.

1. Type a **Name, account or UPN**, or leave it empty.
2. Choose the **Kind**: User, Group, Computer, Contact or OU.
3. Choose the **State**: **Deleted or gone since the backup**, **Changed since the backup**, **Permissions changed
   since the backup**, or **All**.
4. Select **Search**.

The search goes through the backup page by page. **Search further** continues where it stopped. Select a container in
the tree on the left to list only that container; **Whole domain** searches the whole domain again.

Each object of the backup has a state in the live directory:

| State | Meaning |
|---|---|
| unchanged | The live object is as in the backup. |
| changed | Attributes differ, or the object was moved or renamed. |
| deleted | The object was deleted and is in Deleted Objects: with all attributes if the Recycle Bin is on, as a tombstone if not. |
| recycled | Deleted, and past the deleted-object lifetime of the Recycle Bin. |
| gone | Removed from the directory completely, after the tombstone lifetime. |

**Permissions changed since the backup** compares the owner, the explicit permission entries and whether the object
inherits from its parent; such objects carry the mark *permissions*. Audit entries count only in the object's view.

Attributes that the domain controllers keep up themselves (logons, replication data) do not count as changes. Links
such as `manager` or `member` are compared by the object they point to. A move shows as a different container; renaming
an OU changes nothing below it.

## Compare an object

Select an object in the list. Its view shows every attribute in the backup and live, the group memberships in the backup
and live, and for each attribute whether a restore can write it, with the reason if not. **Only differences** hides the
attributes that are the same.

For a changed object, tick the attributes to write back, then select **Restore…**.

Below the memberships, **Permissions** compares the object's security descriptor (see
[Restore permissions](#restore-permissions)).

## Restore permissions {#restore-permissions}

The view of an object shows its permissions in the backup next to the live ones:

- **Owner** and **Inherits from the parent**, each with the backup's value and the live one;
- the permission entries: who, allow or deny, the rights and where they apply (for example *Reset Password* on
  *Descendant user objects*), each marked *both*, *only in the backup* or *only live*;
- the **Audit entries** the same way.

Inherited entries are shown greyed for information: they follow the parent's permissions, so restore the parent to
change them.

To write permissions back to an object that is live:

1. Open the object.
2. Tick what to write. Entries only in the backup are ticked: they are added. Entries only live stay unless you tick
   them: then they are removed. Tick **Owner** or **Inherits from the parent** to set them as in the backup.
3. Select **Restore…** and continue as in [Restore objects](#restore-objects).

The domain controller computes the inherited entries again. The restore sorts the explicit entries: deny before allow.
If you tick several objects in the list with the mark *permissions*, each gets all its explicit entries, its owner and
its inheritance as in the backup. An object that comes back (deleted or gone) gets them from the backup too.

Reading and writing audit entries needs the right "Manage auditing and security log", which domain admins have on
domain controllers. Without it the view says so and only the permissions are compared.

Objects with `adminCount` 1 are protected by AdminSDHolder: within an hour the domain controller holding the PDC role
replaces their permissions with those of `CN=AdminSDHolder,CN=System`. The view and the preview warn about it. Restore
the permissions of AdminSDHolder itself instead, or take the object out of the protected groups first.

## Restore objects

1. Tick the objects in the list (or open one and tick its attributes).
2. Select **Restore…**.
3. Choose the options:
   - **Re-create objects that are gone**: creates objects that are gone anew from the backup.
   - **Add group memberships back**.
   - **Move moved objects back**: moves and renames an object back into its old place.
   - **Container for objects whose container is gone**: empty skips such objects.
   - **New password for accounts without one**: empty leaves restored accounts disabled, and they must change
     the password at the next logon. It is never stored.
4. Read the **Preview**. It lists every write with the object, the old and the new values; nothing is written yet.
   After you change an option, select **Update**.
5. Type the live domain's name into the confirmation field.
6. Select **Restore**.

The restore runs as a session of the kind AD restore, with one task per object and every write in its log. A message
with **Show session** confirms the start. Search again when it has finished to see the new states.

## What a restore does

- Deleted, Recycle Bin on: the object comes back with its objectGUID and SID, its attributes, links and password.
- Deleted without the Recycle Bin, or recycled: the object comes back with its objectGUID and SID. The attributes the
  tombstone lost are written from the backup, and it is added back to its groups. An account gets the password you
  entered and is enabled as in the backup; without a password it stays disabled.
- Gone: with **Re-create objects that are gone**, the object is created anew with its attributes and memberships. It
  gets a new objectGUID and SID: entries for it in the permissions of other objects and references from other
  domains do not follow. Its own permissions are written as in the backup. A re-created computer must join the domain
  again. The preview and the log say so.
- Changed: the chosen attributes are written back. A link to an object that does not exist live is skipped with a
  warning.
- Parents are restored before their children, and links can point to objects restored in the same run.

A restore with **Restore…** never:
- deletes a live object;
- writes passwords or SID history from the backup (only an authoritative restore brings passwords back, see
  [Restore authoritatively](#restore-authoritatively));
- writes permissions you did not choose (except for objects that come back, see
  [Restore permissions](#restore-permissions));
- writes links with binary data;
- touches the configuration partition, except sites, subnets, site links, bridges and transports (see
  [Restore sites](#restore-sites)) and the links of group policies on sites;
- touches the server objects of domain controllers, their NTDS Settings or their connections;
- touches other domains of the forest;
- writes DNS zones or records, except those chosen in the tab **DNS** (see
  [Restore DNS zones and records](#restore-dns)).

The restore writes as the account you opened the directory with, so the domain's own permissions and auditing apply.

## Restore authoritatively {#restore-authoritatively}

An authoritative restore brings objects back exactly as they are in the backup, with their passwords, on every domain
controller of the domain. Only administrators can start it. Use it when:
- accounts must come back with the password they had, for example after a mass change or a deletion without the
  Recycle Bin;
- a whole organizational unit with everything below it is to go back.

For everything else use **Restore…**: it works object by object and Active Directory keeps running.

1. Open a restore point of the domain controller on that same domain controller.
2. Tick the objects in the tab **Objects**. An organizational unit or container brings everything below it.
3. Select **Restore authoritatively…**.
4. Read **Can this be done?**, **What comes back** and **Risks and limits**. Nothing is changed yet.
5. Type the name of the domain controller into the confirmation field.
6. Select **Restore authoritatively**. The session shows every step.

What happens: the agent stops Active Directory on the domain controller, exchanges its database for the one in the
backup, marks the chosen objects as authoritative and starts Active Directory again. The other domain controllers take
over the chosen objects and bring everything else back up to date. Then the agent adds group memberships that are
missing.

Active Directory usually stops for less than a minute, longer with a large database; DNS on that domain controller can
take another minute. Computers use the other domain controllers meanwhile.

### What must be true

A check that says **Not possible** cannot be skipped: each one protects the domain.

- Other domain controllers: at least one other writable domain controller of the domain answers.
- The backup is of this domain controller, and it is not a read-only one.
- Copy of the database: the restore point holds the consistent copy that Windows makes during guest processing.
- Age of the backup: it is younger than the time the forest keeps deleted objects (the tombstone lifetime, 60 or 180
  days by default, or the deleted object lifetime if that is shorter).
- Replication: the last replication of every partition worked in both directions.
- Changes made on this domain controller are on another one too. The restore waits up to two minutes for them.
- Free disk space: the volume of the database has room for a second one.
- Other work: no backup and no other restore runs on the domain controller.
- Chosen objects: users, groups, computers and organizational units of your own. The domain itself, objects that belong
  to Windows, accounts of domain controllers and the account you opened the directory with are refused.

### Only one domain controller

With a single domain controller an authoritative restore is not possible. The database of the backup replaces the whole
directory, and no other domain controller could bring back what is newer: every user, password, group and computer
created or changed since the backup would be lost. Use one of these instead:
- [Restore objects](#restore-objects): everything else stays as it is; accounts deleted without the Recycle Bin need a
  new password.
- [Restore a whole domain controller](#restore-a-whole-domain-controller): the entire domain goes back to the time of
  the backup.

### Risks and limits

- There is no undo. All changes made to the chosen objects since the backup are lost.
- Users sign in with the password from the time of the backup.
- Computers that changed their password since the backup (by default every 30 days) lose their trust with the domain.
  Repair it on the computer with `Test-ComputerSecureChannel -Repair`, or join it to the domain again. The dialog names
  these computers.
- Objects created in a chosen container since the backup stay. Attributes that had never been set before the backup and
  were filled since keep their value, and members added to groups since stay.
- A change made on the domain controller in the last seconds before Active Directory stops can be lost.

If something fails before Active Directory runs with the backup's database, the agent puts the domain controller's own
database back, also after a restart of the computer. The old database stays in the folder `bdfu-previous` next to the
database until the replication works again; then the agent deletes it.

## Restore group policies

1. Open the tab **Group policies**. Each policy shows its **Links in the backup** (the domain, OUs and sites, marked
   *not linked live* where the link is missing now) and its **WMI filter**.
2. Tick the policies to restore. Under **WMI filters** you can also tick filters to restore them on their own, for
   example one that no policy uses.
3. Leave **Add the links back** on to add the links the backup had on the domain, the OUs and the sites where they are
   missing.
4. Leave **Bring the WMI filter back** on to restore each policy's WMI filter if it is deleted, gone or changed.
5. Select **Restore…**.
6. Read the **Preview**.
7. Type the live domain's name into the confirmation field.
8. Select **Restore**.

A restore brings back the policy's files in SYSVOL and its container in the directory, with its permissions from the
backup. The current files are kept aside until the restore is done and come back if it fails. The policy's version goes
up, so the clients apply it again and DFS Replication replicates it. A policy that is gone is created again with the
same id.

A WMI filter is an object of the domain: a deleted one comes back from Deleted Objects, a gone one is created again
with the same id, so the policies that name it find it again. A changed one gets its name and queries from the backup.

Sites are in the configuration partition of the forest. Linking a policy to a site needs rights there, for example as
a member of Enterprise Admins. If the domain controller refuses, the policy is still restored and the log names the
site.

## Restore DNS zones and records {#restore-dns}

The tab **DNS** lists the DNS zones stored in Active Directory, grouped by where they are stored: **Domain**
(DomainDnsZones), **Forest** (ForestDnsZones), **Legacy** (the domain's System container) and other application
partitions. Each zone has a state, as objects have. Zones stored in files are not in the directory and not listed.

Open the backup on a domain controller that is a DNS server for the zones you need. It must hold the partition of the
zone; otherwise the zone is marked unavailable and names the partition.

To restore records or settings of a zone:
1. Open the tab **DNS** and choose the zone on the left.
2. Under **Settings**, tick the changed settings to write back, such as dynamic updates or aging.
3. Under **Names**, the list shows the names that are changed, deleted or gone. **State** → **All** shows every name;
   **Search further** goes on through the backup.
4. Tick the names to restore. Each name lists its records:
   - only in the backup: ticked, the restore adds it;
   - only live: not ticked, tick it to remove it;
   - in both, with another TTL or another kind (static or dynamic): tick it to write it back as in the backup;
   - in both and the same: nothing to choose.

   Ticking a record ticks its name too.
5. Select **Restore…**, read the **Preview**, type the live domain's name into the confirmation field and select
   **Restore**.

To restore a whole zone that was deleted, choose it (state deleted, recycled or gone) and select **Restore…**. It comes
back with all its names and settings.

What a DNS restore does:
- A name that the DNS server marked as deleted (tombstoned), or that is in Deleted Objects, comes back. A name that is
  gone is created again.
- Records keep their TTL from the backup. Dynamic records get the current time as their timestamp, so that aging does
  not remove them at once; static records stay static.
- A name left without records is marked as deleted, as the DNS server does it.
- The zone's serial number goes up past the one of the DNS server on the domain controller, and that server reads the
  zone from the directory at once. If it cannot, the log says so, and it reads the change at its next poll of the
  directory (every 3 minutes by default). Other DNS servers get the change through Active Directory replication.
- A deleted zone that comes back is loaded at the DNS server's next poll. A zone that is gone is created again with a
  new id: its permissions are the defaults of the container, not those of the backup.
- A zone whose name is live in another partition is not restored, because two zones of one name conflict.

## Restore sites {#restore-sites}

The tab **Sites** lists the sites of the forest's configuration partition in the backup, each with its state live:

- **Site**, with its description or location; a site lists the domain controllers it had that are not there live;
- **Subnet**, with its site;
- **Site link (IP)** or **(SMTP)**, with its sites, cost and replication interval;
- **Site link bridge**, with its site links;
- **Transport**, with **Bridge all site links**.

Where the live object differs, the row shows the values live and the attributes that differ. **Only differences** hides
what is as in the backup. Select a row to see all its attributes and permissions, as for an object of the domain.

1. Tick the objects to restore.
2. Select **Restore…**.
3. Leave **Re-create objects that are gone** on to create gone objects anew.
4. Read the **Preview**, type the live domain's name into the confirmation field and select **Restore**.

Sites come back before subnets and site links, so that the subnets and site links point to them again. With the
Recycle Bin on, a deleted site that comes back is in its subnets and site links again by itself. A deleted site comes
back with its NTDS Site Settings and its Servers container, a gone site is created anew with them. The domain
controllers themselves are not restored: a domain controller registers itself in the site of its subnet, or move it in
Active Directory Sites and Services.

The configuration partition belongs to the forest. Writing there needs Enterprise Admins, or rights delegated on the
sites; if the domain controller refuses, the log names the object and the domain controller. The change replicates to
every domain controller of the forest.

## Close the directory

Select **Close** at the top of the page. The copy on the domain controller is deleted.

It is also deleted:
- after 60 minutes without use (by default);
- when the backup server restarts;
- when the agent on the domain controller starts again.

The session of the kind AD explore under **History** logs who opened what, every object someone viewed, and the closing.
**Stop** on that session closes the directory too. If a folder cannot be deleted, the agent's log names its path; an
administrator deletes it by hand.

## Restore a whole domain controller

Restore the VM like any other ([Restore an entire VM](restore-vm.md)). Keep these points in mind:

- A new VM generation id: the restored VM gets a new VM generation id. At its first start, Windows restores Active
  Directory non-authoritatively: it gets a new invocation id, drops its RID pool and takes the newer changes from the
  other domain controllers. Objects deleted since the backup do not come back this way; restore them as objects or
  [authoritatively](#restore-authoritatively).
- The session checks it: the restore session logs the old and the new id. If the id is missing or unchanged, it
  warns: start the VM without network and handle it by hand.
- A VM without a generation id: a VM created from a template without one has none, and its restored copies get none
  either. Every backup of such a domain controller ends with a warning, and the restore wizard warns. Create domain
  controllers from a template with a VM generation id; XCP-ng's Windows templates have one. On XCP-ng an administrator
  checks a VM with `xe vm-param-get uuid=<vm> param-name=generation_id`.
- A copy next to the original has the same name, addresses and computer account. Connect it only to an isolated
  network; the wizard and the session warn when it is powered on.
- Not for domain controllers: quick rollback (vSphere and Hyper-V) and resuming with memory. Both would let the
  domain controller go back in time without Active Directory noticing.

Not done by backdafuckup:
- The recovery of a whole forest. Follow Microsoft's Active Directory Forest Recovery guide.
