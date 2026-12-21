# Restoring DNS zones and records — Shaping Notes

## Scope

The AD explorer gets a DNS tab. It shows the Active Directory-integrated DNS zones of a domain controller's restore
point: zones, their settings, their names and the records of each name. Each is compared with the live DNS data in AD,
and records, names, whole zones and zone settings can be restored. The zones may be in DomainDnsZones,
ForestDnsZones, the domain's legacy `CN=MicrosoftDNS,CN=System`, or a custom application partition.

This is the first of the Active Directory follow-ups on the roadmap. The others (WMI filters and site links,
security descriptors, the configuration partition, authoritative restore, cross-domain) stay for later.

## Decisions (user, 2026-12-21)

- **Order:** the AD follow-ups start with DNS zones. Kubernetes CBT is parked. The test cluster runs Kubernetes 1.32
  with vSphere CSI, which offers the SnapshotMetadata service only in Supervisor and guest clusters.
- **Scope v1:** records, whole zones and zone settings, in every partition that holds zones.
- **Timestamp of dynamic records:** the current time when restored, so they stay a full aging interval until the client
  registers again. Static records stay static.
- **A name with other records live than in the backup:** chosen per record. By default the restore adds the
  backup's records the name lacks and keeps the live ones. A live-only record is removed only when ticked.
- **Layout:** a "DNS" tab in the AD explorer like "Group policies", no visuals. The restore goes through the existing
  plan and confirmation dialog.

## Constraints

- It writes over LDAP as the user's account, as object restores do. It does not go through the DNS server's
  management interface.
- It uses only public specifications ([MS-DNSP] for `dnsRecord` and `dnsProperty`) and no code from purchased
  products.
- Lab tests run in bdfu-lab.local (Recycle Bin on since 2026-12-09) and use only test zones and records I create.

## Context

- **Visuals:** none.
- **References:**
  - the AD explorer and restore: agent `AdQueries`, `AdCompare`, `AdRestorer`, `AdGpoRestorer`, `AdJobs`;
  - server `AdExplores` and `AdEndpoints`;
  - console `AdExplorer.razor`;
  - tests `InMemoryAd`, `AdRestoreTests`, `AdGpoTests` and `ApiIntegrationTests.Ad`.
- **Product alignment:** roadmap "Active Directory, follow-ups", where AD-integrated DNS zones are named. Spec
  2026-11-06-2308 had left DNS out of v1.

## Lab spike results (task 2, 2026-12-21, bdfu-lab-dc1, Windows Server 2025, test zone `bdfu-dns-spike.test`)

- **IFM:** the copy holds DomainDnsZones and ForestDnsZones, and dsamain serves them; its `namingContexts` list both.
  Zones found:
  - `bdfu-lab.local` (DomainDnsZones);
  - `_msdcs.bdfu-lab.local` (ForestDnsZones);
  - `RootDNSServers` (root hints) in DomainDnsZones and in the legacy `CN=MicrosoftDNS,CN=System`.
- **`dnsRecord`** is laid out as [MS-DNSP] 2.3.2.2 says. Spike values:
  - Version 5, rank 0xF0.
  - The serial is the zone's serial at the time of the write. The DNS server rewrites every value of a name with
    the new serial when it changes one.
  - TTL big-endian; timestamp in hours since 1601, 0 for static.
  - Names in `DNS_COUNT_NAME` form; TXT as length-prefixed strings; SRV as priority, weight, port, then the name.
- **`dnsProperty`:** a 20-byte header (data length, name length, flag, version 1, id) and the data. After the data come
  four bytes that do not match the specification. A restore writes the backed-up values unchanged. Comparing uses id
  and data only.
  - Seen on a zone: 0x01 type, 0x02 allow update, 0x08 secure time, 0x10 no-refresh, 0x20 refresh, 0x40 aging state,
    0x12 aging enabled time, 0x90 and 0x92 (empty).
- **Deleting one of a name's records:** the value goes, and the remaining ones get the new serial.
- **Deleting a name's last record:**
  - `dNSTombstoned` becomes TRUE, and one type-0 record holds the deletion time (FILETIME) with TTL 0.
  - The node is deleted from AD after the DNS server's TombstoneInterval: 14 days on this server; earlier versions
    used 7.
- **Deleting a zone through the DNS tools:**
  - The zone is renamed `..Deleted-<zone>` and at once deleted from AD with all its names. Zone and names are in
    that NC's Deleted Objects; with the Recycle Bin all attributes are kept.
  - Reanimating the zone, then its names, under the original DN brings it back. The DNS server loaded it at its next
    poll (130 s), with every record.
- **LDAP writes** are picked up by the DNS server at its polling interval (180 s; seen 110–130 s):
  - a record added to a name;
  - a tombstoned name written back;
  - a new name added.
- **SOA serial:**
  - The DNS server keeps the serial in memory (12, while the SOA in AD said 6), and LDAP writes do not raise it.
  - Secondaries that transfer the zone would not see a restore. What worked:
    1. write the SOA in AD with the server's serial + 1;
    2. run `dnscmd /zoneupdatefromds <zone>`.

    The change was visible at once, and the serial went to 13.

**Consequences for the design:**
- After writing a zone's records, the restore writes the SOA with the DNS server's serial + 1. It reads that serial
  with a DNS query to the DC. Then it asks the local DNS server to reload the zone from AD, so the restore is visible
  at once. If the reload fails, that is a warning: the server picks the change up within its polling interval.
- A deleted zone comes back by reanimation: the zone first, then its names, each under its DN in the backup, which
  also drops the `..Deleted-` name. Without the Recycle Bin the tombstones lack the DNS attributes, so the restore
  writes them back from the backup. The DNS server loads a restored zone at its next poll; the console says so.
- Root hints (`RootDNSServers`) are listed but marked as root hints. They are restorable like a zone.
- The test zone `bdfu-dns-spike.test` stays in the lab for the live checks: it is restored and loaded again, serial 13.

## Standards Applied

- console/help-and-hints: hints, the empty state and terms in the new tab.
- docs/manual-style: the new manual section and the German mirror.
