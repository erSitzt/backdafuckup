# AD follow-ups — Shaping Notes

## Scope

The second round of Active Directory follow-ups, after DNS:

- **Group policies:** a policy's WMI filter and its links on sites are compared and restored, next to the links in
  the domain that come back today.
- **Object permissions:** the security descriptor of an object (explicit permission entries, owner, protection from
  inheritance, audit entries) is compared with the live one and restored entry by entry.
- **Sites:** the configuration partition's sites, subnets, site links and site link bridges are compared and
  restored in a new tab "Sites".
- **Authoritative restore:** a lab spike only. It finds out whether the agent can bring back what LDAP cannot
  (passwords, the original SID after the tombstone lifetime, SID history) without restoring a whole VM. The product
  part is shaped after it, with the user.

Compare and restore across domains stays for later.

## Decisions (user, 2026-12-21)

- **Scope:** all four topics above.
- **Permissions, choice:** per entry, like DNS records. Entries only in the backup are ticked (added back); entries
  only live are kept unless ticked (removed). Owner and "inherits from the parent" can be ticked on their own.
- **Permissions, parts:** DACL, owner and audit settings (SACL). Reading and writing the SACL needs "Manage auditing
  and security log"; without it only DACL and owner are compared, and the dialog says so.
- **Permissions, place:** a "Permissions" section in the object dialog, and a state filter "Permissions changed" in
  the Objects search.
- **Configuration partition, scope:** sites, subnets, site links and site link bridges with their settings, and GPO
  links on sites. Not DC server objects, NTDS Settings or replication connections: the KCC and the DCs manage those.
- **Configuration partition, place:** its own tab "Sites", like DNS. A row opens the existing object dialog.
- **Authoritative restore:** a lab spike first, then decide.
- **Visuals:** none. Standards as for DNS.

## Constraints

- Writes go over LDAP as the user's account, as for object restores. The configuration partition needs Enterprise
  Admins or delegated rights; a refusal names the DC and the object.
- Only public specifications ([MS-DTYP], [MS-ADTS], [MS-GPOL]) and .NET's own `System.Security.AccessControl`. No
  code from purchased products.
- Lab tests run in bdfu-lab.local (Recycle Bin on since 2026-12-09) with test objects I create: a test WMI filter, a
  test site with a subnet and a link, test OUs and users. The authoritative spike runs on dc2 and marks only my test
  objects authoritative. A VM restore of dc2 only after asking the user.

## Context

- **Visuals:** none.
- **References:** see references.md (the DNS and Group policies restore, the object view, the multi-NC fakes).
- **Product alignment:** roadmap "Active Directory, follow-ups" — the items after DNS.

## Standards Applied

- console/help-and-hints — the Sites tab, the permissions section and the WMI filter list get hints and empty states.
- docs/manual-style — new manual sections in English and German.

## Lab spike (task 2, 2026-12-21, bdfu-lab dc1, my test objects only)

- **`*` does not return `nTSecurityDescriptor`.** Objects never compared permissions so far, and a search must ask
  for it by name.
- **The SACL:** without the SD flags control a DC returns owner, group, DACL and SACL when the account holds "Manage
  auditing and security log" (the lab's Administrator does). The control with `Sacl` alone returns only the SACL.
  dsamain serves the same (backup and live bytes were equal right after the backup).
- **The backup holds every NC:** domain, configuration, schema, DomainDnsZones, ForestDnsZones. In the
  configuration NC there are the sites, subnets, site links, bridges and 82 extended rights (`rightsGuid`).
- **Writing a DACL** (Replace `nTSecurityDescriptor` with the DACL flag):
  - The inherited ACEs sent are ignored: the DC computes them again from the parent. The explicit ones are stored
    first, then the inherited ones.
  - The DC does not sort the explicit part: a deny appended after allows stays after them. The restore must put
    explicit denies before explicit allows itself.
  - Setting `DiscretionaryAclProtected` with the inherited ACEs in the DACL makes them explicit copies (35 → 37
    explicit, 0 inherited). Clearing it again keeps the copies and adds the inherited ones (37 + 26). The restore
    therefore sends only the chosen explicit ACEs and the protection as chosen.
- **Owner** (OWNER flag): set to a group by the Administrator without trouble. **SACL** (SACL flag): an audit entry
  added.
- **A deleted site** (`Remove-ADObject -Recursive`): the site and its `Servers` container stay in `CN=Sites` as
  deleted objects (renamed `…\0ADEL:<guid>`, not moved to Deleted Objects); `NTDS Site Settings` goes to
  `CN=Deleted Objects,<config>` with that lastKnownParent. The site link loses the site in `siteList`, and the subnet
  loses `siteObject` (link values to a deleted object are hidden). So sites must be matched by objectGUID with
  Show-Deleted in the whole configuration NC, and a restore of a site must also bring back its children.
- **Test objects in the backup** (restore point of 2026-12-21 14:40): WMI filter `bdfu-wmi-test`, policy
  `bdfu-gpo-test` (uses the filter, linked to the site), site `bdfu-site-test` with subnet `192.0.2.0/24`, link
  `bdfu-link-test` (cost 150, 60 min), bridge `bdfu-bridge-test`, OU `OU=bdfu-acl-test,OU=Lab` (LabGroupA may reset
  passwords of users below, LabGroupB may read, an audit entry for Everyone), user `bdfu-auth01` in it.

## Live test (task 8, 2026-12-21, 0.5.0 `23a7f9f` on the test instance, bdfu-lab dc1 and dc2, my test objects only)

Runbook H21–H25 against a fresh restore point of dc1; every restore checked on dc1 and, after replication, on dc2.

- **H21 passed.** WMI filter deleted, the policy's link on the test site removed. The policy itself is *unchanged*
  (container and files are), the filter *deleted* and used by it. The restore reanimated the filter (same id) and
  added the site link.
- **H22/H23 passed.**
  - The search *Permissions changed* found exactly the two objects I changed: the test OU and `Administrator`.
  - .NET merged the new *Authenticated Users: Create child* entry into the existing *Read* entry of the same trustee,
    so live had one changed entry. The compare shows that as "Read" only in the backup and "Read, Create child" only
    live, and ticking both restores it.
  - Afterwards `Get-Acl` matched the state before: owner, entries in canonical order, the audit entry, and the 26
    inherited entries unchanged.
  - `Administrator` (adminCount 1) got the AdminSDHolder note in the dialog and a warning in the preview and the
    session.
- **H24 passed.** The site link's cost and siteList were restored through the object view of the configuration
  partition.
- **H25 passed.**
  - The site and its Servers container were deleted in place; NTDS Site Settings and the subnet went to Deleted
    Objects.
  - The restore order was: site, settings, servers, subnet.
  - The link had the site again without restoring it: the Recycle Bin restores the links to a reanimated object.
- **Found and fixed:**
  - Sites tab and WMI filter list: every object showed as *changed* (objectCategory, siteObject, siteList,
    siteLinkList, …). The backup was read without the extended DN control, so its DN values could not be compared by
    GUID with the live ones. `SearchAll` now takes `extendedDn`. The in-memory directory now strips the extended form
    of every DN value, as a DC does, so tests catch this.
  - Trustees with a foreign security principal (`CN=S-1-5-11,CN=ForeignSecurityPrincipals`) were shown by SID. A name
    that is only the SID now gives way to the well-known name.
  - The preview said "back from Deleted Objects" for a site deleted in place. It now says "undeleted where it is".
