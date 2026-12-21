# Plan: Restoring Active Directory-integrated DNS zones and records (spec 2026-12-21-0935-ad-dns-restore)

## Context

On 2026-12-21 the user chose the AD follow-ups as the next topic ("3 anfangen") and agreed to start with DNS zones.
Kubernetes CBT was checked and parked: the test cluster runs Kubernetes 1.32 and vSphere CSI, which offers CBT only in
Supervisor and guest clusters.

**What exists**
- The AD explorer (`/ad/{RestorePointId}`) opens a DC's restore point: the backed-up ntds.dit (IFM copy) is served by
  `dsamain` on a live DC of the same domain and compared over LDAP with the live directory by the guest agent. It has
  two tabs, Objects and Group policies, and restores objects (reanimate, re-create, write attributes, memberships) and
  GPOs in one confirmed session.
- Every query and restore is rooted at the domain NC. DomainDnsZones, ForestDnsZones and other application
  partitions are never read. `dnsRecord` and `dnsProperty` are not in the agent's binary attribute list. DNS was
  out of scope in spec 2026-11-06-2308.

**User decisions (2026-12-21)**
- **Scope:** records, whole zones and zone settings, in all places zones live: DomainDnsZones, ForestDnsZones, the
  legacy `CN=MicrosoftDNS,CN=System` of the domain, and custom application partitions.
- **Timestamp:** dynamic records come back with the current time, so they stay a full aging interval. Static records
  stay static.
- **Conflicts:** chosen per record. By default the restore adds the records the backup has and the live name lacks,
  and keeps the live ones. A live-only record is removed only when ticked.
- **Layout:** a "DNS" tab like "Group policies", no visuals. Restore goes through the existing plan and confirmation
  dialog. Standards: `console/help-and-hints` and `docs/manual-style`.

## Design

### A. DNS in Active Directory (confirmed in the lab spike, results in shape.md)
- **Zone:** `dnsZone` `DC=<zone>,CN=MicrosoftDNS,<NC>`. Its settings are in `dnsProperty` (binary, [MS-DNSP] 2.3.2.1):
  type, dynamic updates, aging, refresh and no-refresh intervals, scavenging servers and others.
- **Name:** `dnsNode` `DC=<name>,DC=<zone>,…`; the apex is `@`. Records are in `dnsRecord` (binary, multi-valued,
  [MS-DNSP] 2.3.2.2): type, rank, flags, serial, TTL (big-endian), timestamp (hours since 1601, 0 = static), data.
- **Deleted record:**
  - The DNS server removes the value.
  - If it was the name's last record, the node gets `dNSTombstoned` TRUE and one type-0 record holding the deletion
    time.
  - Days later the DNS server deletes the node from AD, and it goes to that NC's Deleted Objects.
- **Deleted zone:** the zone is renamed `..Deleted-<zone>` and at once deleted from AD with all its names, into
  that NC's Deleted Objects.
- **How the DNS server notices writes:** it reads AD changes on its polling interval (180 s by default). It keeps the
  SOA serial in memory, and LDAP writes do not raise it. Writing the SOA with its serial + 1 and running
  `dnscmd /zoneupdatefromds` makes a restore visible at once and raises the serial.
- **Where the NCs are:** the backup's NCs come from dsamain's rootDSE `namingContexts`. Every NC with a
  `CN=MicrosoftDNS` container holds zones. The live DC must hold the same NC. If it doesn't, the error names the
  DC and NC and says to open the backup on a DC that is a DNS server.

### B. Agent: reading and comparing (Backdafuckup.Agent.Core)
- **Binary attributes:** `dnsRecord` and `dnsProperty` join the `Binary` list (`WindowsAdEnvironment.cs:390`).
- **`DnsRecordCodec`:** parses and writes `dnsRecord` values. Text for A, AAAA, NS, CNAME, PTR, MX, SRV, TXT, SOA
  and the tombstone type; other types are shown as type number plus hex. Each record has a key (type plus data) for
  matching.
- **`DnsPropertyCodec`:** parses and writes `dnsProperty` values. Known ids get names and readable values; unknown
  ones are shown as hex.
- **`AdDns` (reader):**
  - *Zones:* every zone of the backup with its NC, partition label, name and state. The live zone is matched by
    objectGUID, with Show-Deleted.
    - Zone states: unchanged, changed, deleted, recycled, gone.
    - `deleted (DNS)` is a live zone renamed to `..Deleted-…`.
  - *One zone:* its settings, backup against live per property.
  - *Names:* one page of a zone's names, searched by text and filtered by state. Each name is matched by name in the
    live zone; a name with no live node is looked up by objectGUID among deleted objects.
    - Name states: unchanged, changed, deleted (tombstoned, in Deleted Objects, or gone).
    - Each name lists its records: in both (same or changed TTL or static/dynamic), only in the backup, only live.
- **Agent jobs:** new kinds `dns-zones`, `dns-zone` and `dns-names` in `AdJobRunner.Run` (`AdJobs.cs:682`).
- **Capability:** `ad-dns-v1`. The server tells the user to update the agent on a DC whose agent lacks it.

### C. Agent: restoring (`AdDnsRestorer`, inside the existing plan and restore jobs)
- **Request:** `AdJobRequest.Dns` lists the zones to restore. Each holds:
  - the zone GUID;
  - `Zone` (bring the zone back if it is deleted or gone);
  - the settings to write;
  - the names to restore, each with the backup record keys to add and the live record keys to remove.
- **Zone steps:**
  - A zone renamed `..Deleted-` is renamed back, and its `dnsProperty` is restored from the backup.
  - A zone in Deleted Objects is reanimated with its NC as root, reusing `AdRestorer`'s reanimation.
  - A gone zone is added anew with its settings.
  - Chosen settings are written with Replace of the chosen `dnsProperty` values.
- **Name steps:**
  - Tombstoned: `dNSTombstoned` FALSE, `dnsRecord` replaced.
  - In Deleted Objects: reanimated, then `dnsRecord` written.
  - Gone: `dnsNode` added.
  - Otherwise: one Modify that adds the chosen backup records and deletes the chosen live ones.
- **After a zone's names are written:**
  - The SOA in AD is written with the DNS server's serial + 1, read by a DNS SOA query to the DC.
  - The local DNS server reloads the zone from AD (`dnscmd /zoneupdatefromds`, through `IAdEnvironment`). A failure
    is a warning: the server picks the change up within its polling interval.
  - A restored zone is loaded at the server's next poll; the log says so.
- **Written records:**
  - Serial: the new SOA serial.
  - Timestamp: now (hours since 1601) for dynamic records; static ones stay 0.
  - TTL, rank and flags: as in the backup.
- **Plan and log:** the plan shows every step as text, e.g. `web01 A 10.0.0.5 (TTL 1200, dynamic)`. The log names the
  DC, the NC and the DN.
- **Rights:** the user's account, as with objects (Domain Admins or DnsAdmins with rights on the zone).

### D. Server and API (`/api/ad`)
- **Read endpoints:**
  - `GET /explores/{id}/dns/zones`
  - `GET /explores/{id}/dns/zones/{guid}`: settings
  - `POST /explores/{id}/dns/zones/{guid}/names`: text, states, cookie
- **Restore request:** `AdRestoreRequestDto` gets `Dns` (`AdDnsRestoreDto`). The plan and restore endpoints are
  unchanged.
- **Roles and sessions:** the same roles, RBAC scope and confirmation as object restores (RestoreOperator on the DC).
  The session log and audit name the zones and names.
- **Code:** `AdExplores` gets `DnsZonesAsync`, `DnsZoneAsync` and `DnsNamesAsync`, like Tree and Search; the role
  entries go in `EndpointRoles`.

### E. Console (`AdExplorer.razor`, new tab "DNS")
- **Zone list:** zones grouped by partition (Domain, Forest, Legacy, `<custom NC>`), each with a state chip and a
  Restore checkbox for deleted or gone zones.
- **Selected zone:**
  - Settings table: backup against live, changed rows tickable.
  - Names table: search, state filter, paging ("Search further"). It shows each name's state and, when expanded, its
    records as backup and live columns with a checkbox per record. Defaults: backup-only ticked (add), live-only
    unticked (remove).
- **Restore:** a "Restore…" button collects the choices and opens the existing plan dialog.
- **Help:** a `Hint` (manual `active-directory#restore-dns`) and an empty state "No DNS zones in the backup." Wording
  follows `console/help-and-hints`.

### F. Manual (en + de)
- `active-directory.md`:
  - new section **Restore DNS zones and records** (`#restore-dns`): what it brings back, timestamps, per-record
    choice, rights, the DC must be a DNS server, polling delay;
  - the "not in v1" line about DNS goes.
- `pages/ad-explorer.md`: the DNS tab.
- German mirror per the rules.

## Tasks
1. **Save the spec documentation** (done 2026-12-21):
   - `agent-os/specs/2026-12-21-0935-ad-dns-restore/` with plan.md, shape.md, standards.md and references.md;
   - roadmap entry "in progress" under the AD follow-ups.
2. **Lab spike** (done 2026-12-21, results in shape.md; bdfu-lab dc1, test zone `bdfu-dns-spike.test` only):
   - Does the IFM copy hold DomainDnsZones and ForestDnsZones? Look at dsamain's namingContexts.
   - Byte dumps of `dnsRecord` and `dnsProperty` for each record type, to use as codec test vectors.
   - Delete a record, the last record of a name, and a test zone through the DNS tools; read the AD states.
   - Write a record over LDAP: how long until the DNS server answers it, and does the SOA serial move?
   - Results go into the spec's shape.md.
3. **Codecs and multi-NC fakes** (done 2026-12-21):
   - `DnsRecordCodec` and `DnsPropertyCodec` with tests (spike vectors plus [MS-DNSP] layouts);
   - `InMemoryDirectory` with several NCs (namingContexts, Deleted Objects per NC);
   - the `Binary` list.
4. **Agent reader** (done 2026-12-21): `AdDns` with the three job kinds and capability `ad-dns-v1`. Tests for every
   zone and name state and every record comparison.
5. **Agent restorer** (done 2026-12-21): `AdDnsRestorer`, plus `AdRestorer` reanimation rooted at a given NC. Plan
   and restore tests:
   - add, keep or remove records;
   - untombstone;
   - reanimate or re-create a name;
   - rename a `..Deleted-` zone back, reanimate a zone, re-create a zone;
   - settings;
   - timestamp and serial;
   - a DC without the NC.
6. **Server and API** (done 2026-12-21): DTOs, `AdExplores`, endpoints, roles, session log and audit. Integration
   tests in `ApiIntegrationTests.AdDns` with `FakeGuestAgent`:
   - zones, a zone, names;
   - plan and restore end to end;
   - 403 for ReadOnly, and an agent without `ad-dns-v1`.
7. **Console** (done 2026-12-21): the DNS tab. bUnit tests:
   - zone groups and states;
   - settings ticks;
   - name records with the default ticks;
   - restore opens the plan with the choices;
   - ReadOnly sees no restore.
8. **Manual en + de, lab runbook checks** (H16–H20), roadmap (done 2026-12-21).
9. **Wrap-up** (live checks H16–H19 passed 2026-12-21, see shape.md):
   - full suite, forbidden-word scan, commit, push to main, CI incl. Windows, deploy when idle;
   - live checks H16+ in bdfu-lab through the deployed test instance (lab test zone only);
   - memory and roadmap marked done.

## References
- `src/Backdafuckup.Agent.Core/AdJobs.cs:682` (job dispatch), `AdQueries.cs` (tree, search, object), `AdCompare.cs`
  (states, value comparison), `AdRestorer.cs` (reanimation `:161`, lookup `:567`), `AdGpoRestorer.cs` (a special
  object type inside plan and restore).
- `src/Backdafuckup.Agent/WindowsAdEnvironment.cs:390` (Binary list), `:408` (no referral chasing).
- `src/Backdafuckup.Agent.Protocol/AdProtocol.cs` (job kinds, request, result), `AgentProtocol.cs:115-127`
  (capabilities).
- `src/Backdafuckup.Server/Ad/AdExplores.cs` (jobs, restore session `:293`, capability check `:691`),
  `Api/AdEndpoints.cs`, `Contracts/Ad.cs`.
- `src/Backdafuckup.Web/Pages/AdExplorer.razor` (tabs `:116`/`:204`, restore dialog `:331`).
- `tests/Backdafuckup.Agent.Tests/InMemoryAd.cs`, `AdRestoreTests.cs`, `AdGpoTests.cs`;
  `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.Ad.cs`.
- [MS-DNSP] 2.3.2.1 dnsProperty, 2.3.2.2 dnsRecord, 2.2.2.1.1 DNS_RECORD_TYPE (public Microsoft open specifications).

## Verification
- **Agent tests:**
  - codec vectors from the lab spike;
  - reader states;
  - restorer plan and restore against the multi-NC in-memory directory.
- **Other tests:** server integration tests for the endpoints and a restore session; bUnit tests for the tab; the
  manual tests (22).
- **Full suite and CI:** the full suite in `$S/wt-suite`, then CI green on Linux, Windows and integration.
- **Live in bdfu-lab, through the deployed test instance, on a test zone I create:**
  - back up dc1;
  - delete a record, a whole name and the test zone;
  - open the backup, check the DNS tab's states, restore each;
  - check with `Resolve-DnsName` on the DC that the DNS server answers again;
  - check the timestamp (dynamic: now) and the SOA serial.
