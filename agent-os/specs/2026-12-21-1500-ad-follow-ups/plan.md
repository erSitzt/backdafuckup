# Plan: AD follow-ups — GPO WMI filters and site links, object permissions, sites, authoritative-restore spike

## Context

DNS restore is done (b7598da, live H16–H19). On 2026-12-21 the user said "ja, mach mit den AD-Folgethemen weiter" and
chose **all four** topics from the roadmap's "Later" list. Compare/restore across domains stays later.

**What exists**
- The AD explorer (`/ad/{RestorePointId}`) serves the backup's ntds.dit through `dsamain` on a live DC and compares
  it with the live directory over LDAP. Tabs: Objects, Group policies, DNS. Restores go through one plan and
  confirmation dialog and one session.
- Permissions:
  - `nTSecurityDescriptor` is read and written only for group policy containers (`AdGpoRestorer.cs:197`).
  - It is read with the DACL flag only (`WindowsAdEnvironment.cs:581–597`).
  - Objects never compare permissions.
- GPO links come back only from containers in the domain NC (`AdGpoRestorer.AddLinks`, `:237`). GPOs linked to
  sites, and WMI filters (`msWMI-Som` in `CN=SOM,CN=WMIPolicy,CN=System`), are not handled.
- The configuration partition is in the backup: dsamain lists it in `namingContexts`. Only `ReadLiveFacts`
  (`AdJobs.cs:372`) reads it, for lifetimes and the Recycle Bin.
- `AdRestorer` reanimation already works rooted at another NC (built for DNS in `AdDnsRestorer`).

**User decisions (2026-12-21)**
- **Scope:** all four:
  - GPO WMI filters and site links;
  - object permissions;
  - the configuration partition;
  - authoritative restore.
- **Permissions:**
  - chosen **per entry, like DNS**: entries only in the backup are ticked; entries only live are kept unless ticked;
  - owner and "inheritance off" can be ticked on their own;
  - covers DACL, owner **and audit settings (SACL)**;
  - shown in the **object dialog**, plus a search state filter **"Permissions changed"**.
- **Configuration partition:**
  - covers sites, subnets, site links and site link bridges, with their settings;
  - no DC server objects or replication connections;
  - its own tab **"Sites"**.
- **Authoritative restore:** a **lab spike first**. Shaping the product part comes after, with the user.
- No visuals. Standards: `console/help-and-hints` and `docs/manual-style`. References: the DNS and Group policies
  tabs.

## Design

### A. GPO: WMI filters and site links (Group policies tab)
- **Reader:**
  - The GPO list gets the policy's WMI filter: `gPCWQLFilter` `[domain;{id};0]` points to `msWMI-Som` with
    `msWMI-ID`. The row shows the filter's name and its state, same states as objects.
  - The GPO list gets the policy's links, in the domain and on sites. Sites are searched in
    `CN=Sites,<configuration NC>`, `objectClass=site`, with `gPLink`.
  - A list "WMI filters" under the policies shows every filter of the backup with its state, including filters no
    policy uses.
- **Restore** (`AdGpoRestorer`):
  - **WMI filter:** the choice "Bring the WMI filter back".
    - A deleted or recycled filter is reanimated (`AdRestorer`, root: the domain NC).
    - A gone filter is added with `msWMI-ID`, `msWMI-Name`, `msWMI-Parm1/2`, `msWMI-Author` and the times from the
      backup. The id stays, so `gPCWQLFilter` still matches.
    - A changed filter gets the backup's query (`msWMI-Parm2`) and name.
    - `gPCWQLFilter` is set as in the backup.
    - A filter can also be restored on its own from the WMI filter list.
  - **Site links:** "Add the links back" now covers sites too.
    - The live site is found by objectGUID and gets the `gPLink` segment.
    - The plan names each site. A failed write (rights) is an error that names the site, the DC and the Enterprise
      Admins requirement; the rest still runs.
- **Capability:** `ad-gpo-wmi-v1`.

### B. Object permissions (object dialog and search filter)
- **Reading:**
  - `IAdDirectory.ReadSecurityDescriptor(dn, parts)` takes the parts wanted: owner, group, DACL, SACL. The SD flags
    control is set from them.
  - The SACL needs "Manage auditing and security log" (the user's account). If it cannot be read, the dialog says
    so and only DACL and owner are compared.
  - Search reads `nTSecurityDescriptor` with owner+DACL on both sides, so that it can mark objects
    "Permissions changed".
- **`AdSecurity` (new, Agent.Core):**
  - Parses with `RawSecurityDescriptor` / `CommonAce` / `ObjectAce` (`System.Security.AccessControl`, part of .NET,
    works on Linux for the tests).
  - Each **explicit** ACE becomes an entry with:
    - the trustee: a SID resolved by objectSid in live and backup, else a table of well-known SIDs;
    - allow or deny, and the rights as text (Full control, Read, Write, Create/Delete child, Reset password …);
    - the object type and the inherited object type, as names from a GUID map (attributes, classes, property sets,
      extended rights);
    - "applies to": this object, this and descendants, descendant `<class>`;
    - a key: the canonical ACE without the INHERITED flag.
  - Inherited ACEs are listed read-only ("inherited from the parent"). They follow the parent's permissions.
  - **GUID map:** `schemaIDGUID` of attributeSchema and classSchema, and `rightsGuid` of `controlAccessRight` in
    `CN=Extended-Rights,<config NC>`. Loaded once per mount, next to `AdSchema.Load`.
- **Compare:** each entry is in both, only in the backup, or only live. The owner and the DACL protection ("inherits
  from the parent" on or off) are compared too, and SACL entries the same way. An object whose explicit entries,
  owner or protection differ gets `PermissionsChanged`.
- **Restore** (`AdRestorer` gets a permissions step; the request adds `Permissions` per object):
  1. The new descriptor is the live one, with the chosen backup entries added and the chosen live entries removed.
  2. Explicit ACEs are sorted canonically: explicit deny, then explicit allow. Inherited ACEs stay as the DC computes
     them.
  3. Owner and protection are applied when ticked.
  4. It is written with SD flags only for the parts touched (OWNER 0x1, DACL 0x4, SACL 0x8).
  - A re-created or reanimated object can take the backup's whole explicit DACL in the same plan. This is the default
    for objects that come back.
  - **AdminSDHolder:** an object with `adminCount` 1 gets a warning: the DC rewrites its permissions from
    `CN=AdminSDHolder,CN=System` within an hour, so restore AdminSDHolder instead. AdminSDHolder itself can be
    restored like any object.
- **Console (object dialog):**
  - A section "Permissions" with Owner, "Inherits from the parent", and the entries as rows. Each row shows the
    trustee, allow/deny, rights, applies to, and backup/live/both, with a checkbox. Inherited entries are greyed. Audit
    entries are in a second block.
  - Default ticks: backup-only entries.
  - The Objects search gets a state chip "Permissions changed".
- **Capability:** `ad-permissions-v1`.

### C. Configuration partition: tab "Sites"
- **Reader** (`AdSites`, new; job kinds `sites` and `site-object`):
  - **Lists** from `CN=Sites,<config NC>` of the backup:
    - sites, with their `NTDS Site Settings` (options, schedule) and GPO links;
    - subnets (`siteObject`, location, description);
    - site links under `CN=IP` and `CN=SMTP` (`siteList`, cost, `replInterval`, schedule, options);
    - site link bridges (`siteLinkList`);
    - the transports' options ("bridge all site links").
  - **Matching and states:** each object is matched live by objectGUID with Show-Deleted in the config NC. The
    states are those of objects: unchanged, changed, deleted, recycled, gone.
  - **Excluded:** `CN=Servers` and everything below it (DC server objects, NTDS Settings, connections). A site whose
    backup had servers that are not there live gets a note: DCs register themselves; move them in Sites and Services.
- **Detail:** clicking a row opens the existing object dialog, generalized to an NC root (`AdQueries.Object(guid,
  schema, root)`). Attribute ticks, the diff and permissions work as for domain objects. DN values (siteObject,
  siteList) are resolved by GUID as today.
- **Restore:** `AdRestorer` with root = the config NC.
  - Deleted: reanimate.
  - Gone: re-create. A re-created site also gets its `CN=NTDS Site Settings` (nTDSSiteSettings) and `CN=Servers`
    (serversContainer) children.
  - Changed: write the ticked attributes.
  - Order in the plan: sites, then subnets, then site links, then bridges, so that DN values resolve.
  - Rights: Enterprise Admins or delegated rights on the config NC. A refusal names the DC and the object.
- **Capability:** `ad-sites-v1`.

### D. Authoritative restore: lab spike only (results in shape.md, then a new shaping round)
- **Question:** can the agent bring back what LDAP cannot (passwords, the original SID past the tombstone lifetime,
  SID history) without restoring a whole VM?
- **Variant 1, preferred because it touches no VM disks.** On lab dc2:
  1. Stop AD DS (restartable AD DS).
  2. Set the current database aside.
  3. Put the backup's database in place.
  4. Set "Database restored from backup", so the DC takes a new invocationId.
  5. Run `ntdsutil "activate instance ntds" "authoritative restore" "restore subtree <OU>"`.
  6. Start AD DS.
  - Then check on dc1: the test user's password and SID came back, it replicates, and the event log shows no USN
    rollback.
- **Variant 2, only after asking the user (it replaces dc2's disks):** in-place VM restore, DSRM, ntdsutil.
- **Test objects:** only my own test users in OU `Lab`. Everything else in dc2's database is restored
  non-authoritatively and is overwritten by replication.
- The outcome goes to the user: feasible or not, the steps, the risks, a proposal for the product part.

### E. Server, API, console, manual (shared)
- **API:**
  - `GET /explores/{id}/sites` and `GET /explores/{id}/objects/{guid}?root=config`;
  - the WMI filters list in the GPO call;
  - `Permissions` on the object view and the restore request;
  - a `permissions` state filter in search.
- **Server code:** the same roles and RBAC as object restores. Each new call has a capability check with a message
  to update the agent on that DC. The session log and audit name the sites, filters and permission entries.
- **Manual (en + de):**
  - `active-directory.md` gets the sections `#restore-permissions`, `#restore-sites`, and WMI filters and site links
    under `#restore-group-policies`;
  - the "A restore never …" list is updated;
  - `pages/ad-explorer.md` gets the Sites tab and the permissions section;
  - the German mirror follows the rules.

## Tasks
1. **Save the spec:**
   - `agent-os/specs/2026-12-21-1500-ad-follow-ups/` with plan.md, shape.md, standards.md and references.md;
   - the roadmap entry "in progress" (local, uncommitted).
2. **Lab spike, read-only plus my own test objects** (bdfu-lab dc1 and dc2). Questions:
   - Does `*` return `nTSecurityDescriptor`?
   - Can dsamain serve the SACL?
   - Can the explore credential read the SACL?
   - Is the config NC fully in the IFM backup?
   - What happens to a WMI filter deleted through the GPMC (tombstone or recycled)?
   - What do a deleted test site, subnet and site link look like with the Recycle Bin on?
   - Byte dumps of SDs as test vectors.
   - Results go into shape.md.
3. **GPO WMI filters and site links** (A): reader, restorer, API, the Group policies tab, tests (InMemoryAd with a
   config NC), manual. Commit.
4. **Permissions, agent:**
   - `AdSecurity` (parse, compare, the merged descriptor), the GUID map, SD reads with parts, the search flag;
   - restore steps and the AdminSDHolder warning;
   - tests with spike vectors.
5. **Permissions, server and console:**
   - API, the object dialog section, the search filter;
   - bUnit and integration tests;
   - manual.
   - Commit.
6. **Sites:**
   - `AdSites`, the NC-rooted object view and restore, the job kinds;
   - API, the Sites tab;
   - tests (states, order, a re-created site with its children);
   - manual.
   - Commit.
7. **Authoritative-restore spike** (D, variant 1 on dc2; done 2026-12-21: feasible, see shape.md).
   - Results go into shape.md and a short report to the user.
   - No product code.
8. **Lab runbook checks** H21 onwards for A–C (H21–H25 passed 2026-12-21, see shape.md).
9. **Wrap-up:**
   - full suite per phase, the forbidden-word scan, push to main, CI including Windows, deploy when idle;
   - live checks through the test instance (only my own test objects: a test WMI filter, a test site, subnet and
     link, test-user permissions);
   - memory and roadmap.

## References
- `src/Backdafuckup.Agent.Core/AdGpoRestorer.cs` (`AddLinks :237`, the DACL step `:197`), `AdRestorer.cs`
  (reanimate or re-create, `:164`/`:305`), `AdDnsRestorer.cs` (NC-rooted restore, per-entry choice), `AdCompare.cs`
  (states, `NotRestored`), `AdQueries.cs` (`Object :65`, `Classify :131`), `AdSchema.cs` (load per mount), `AdJobs.cs`
  (dispatch `:720`, `ReadLiveFacts :372`).
- `src/Backdafuckup.Agent/WindowsAdEnvironment.cs:465` (Binary list), `:581–597` (SD read and write).
- `src/Backdafuckup.Web/Pages/AdExplorer.razor` (tabs `:116`/`:204`/`:233`, object dialog `:400`).
- `src/Backdafuckup.Server/Ad/AdExplores.cs`, `Api/AdEndpoints.cs`, `Contracts/Ad.cs`.
- `tests/Backdafuckup.Agent.Tests/InMemoryAd.cs` (multi-NC from DNS), `AdGpoTests.cs`, `AdDnsTests.cs`;
  `tests/Backdafuckup.Web.Tests/AdExplorerDnsTests.cs`.
- Public specs:
  - [MS-DTYP] 2.4.6 SECURITY_DESCRIPTOR and 2.4.4 ACEs;
  - [MS-ADTS] 3.1.1.3.4.1.11 (SD flags control) and 6.1.1.2.6 (Extended-Rights);
  - [MS-GPOL] (gPLink, gPCWQLFilter).

## Verification
- **Agent tests:**
  - the SD parse and merge with spike vectors;
  - permission compare and restore (add, remove, owner, protection, SACL, AdminSDHolder warning);
  - WMI filter states and restore (reanimate, re-create with the same id, gPCWQLFilter);
  - site links;
  - sites, subnets and links: states, order, a re-created site with its children.
- **Other tests:**
  - server integration tests per endpoint, plus 403 and an old agent;
  - bUnit for the Group policies changes, the object dialog permissions and the Sites tab;
  - the manual tests.
- **Full suite and CI:** the full suite on each pushed sha, then CI green on Linux, Windows and integration.
- **Live in bdfu-lab through the test instance, my own test objects only:**
  - back up dc1;
  - delete a test WMI filter, a test site link on a policy, and a test site with its subnet and link;
  - change the permissions on a test OU (add and remove a delegation) and its audit entries;
  - restore each and check with `Get-Acl` / `Get-ADReplicationSite` / `Get-GPO` on dc1, and that dc2 replicates.
- **Authoritative spike:** check on dc1 that a test user's old password works after the restore, the SID matches the
  backup's, and no USN-rollback events appear.
