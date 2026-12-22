---
routes: [/ad/{RestorePointId:guid}]
manual: active-directory#open-the-directory-of-a-backup
---
# Active Directory Objects

The directory in the backup of a domain controller, compared with the live directory. Restore single objects,
attributes, group policies or DNS zones and records.

## Everyone
- States: changed, deleted, recycled and gone are relative to the live directory now; unchanged objects are as in the
  backup.

## Restore operator
- Choose the **Domain controller** and a **Windows account of the domain** (a domain admin), then **Open**.
- **State** → **Deleted or gone since the backup** is the default list; **Search further** goes on through the backup.
- Tick objects and select **Restore…**; the **Preview** shows every write before you confirm with the domain's name.
- **Group policies**: each policy shows its links (domain, OUs, sites) and WMI filter; a restore adds missing links
  and brings back the filter. **WMI filters** can be ticked on their own.
- Open an object: **Permissions** compares owner, inheritance, permission and audit entries; entries only in the backup
  are ticked. **State** → **Permissions changed since the backup** finds objects whose permissions differ.
- **Sites**: sites, subnets, site links, bridges and transports of the forest; tick what differs and restore. Writing
  there needs Enterprise Admins.
- **DNS**: choose a zone, tick changed settings and names; records only in the backup are ticked, live-only ones are
  removed only when ticked. A deleted zone is restored whole.
- Select **Close** when you are done: the open copy holds every password hash of the domain.

## Administrator
- **Restore authoritatively…** brings the ticked objects back with their passwords, an organizational unit with
  everything below it. Active Directory stops on this domain controller for a short time; the dialog shows every
  condition and risk first.
