# Authoritative restore of AD objects: shaping notes

## Scope
Bring objects and whole OUs of the domain partition back from a restore point with their original passwords, on the
domain controller the backup is of, without restoring its VM.

## Decisions (user, 2026-12-22)
- Objects and whole OUs. The domain root, system containers, domain controllers and other partitions stay locked.
- Strict checks without an override. All conditions and risks are shown to the user clearly and understandably.
- A domain with only one DC: refused, with the reason and the alternatives (ordinary restore, restore of the DC's VM).
- Administrators only.
- Its own dialog in the AD explorer, no visuals.

## Context
- **Visuals:** none
- **References:** see references.md
- **Product alignment:** follows the AD follow-ups; the lab spike there showed that the procedure works.

## Standards applied
- console/help-and-hints: the dialog explains checks and risks.
- docs/manual-style: the manual pages, English and German.

## Second lab spike (2026-12-22, lab dc2, five runs)
Test tree: an OU with a nested OU, three users and a group, plus a group outside. After the copy: one password reset,
one user removed from both groups, the nested OU deleted, a new user created.

- **Subtree restore works.** Deleted users came back with their passwords, SIDs and groups. What was created or set only
  later stayed. Nothing outside the tree changed.
- **Outage:** NTDS was stopped for 3 to 4 s with a 96 MB database that already lay on the same volume. Kerberos,
  intersite messaging and DFSR are back at once; DNS on that DC stays in StartPending for about 30 s.
- **Memberships:** a user who was only *removed* from groups does not get them back, even if the group is in the
  restored tree. The product adds them itself, for users (`memberOf`) and for restored groups (`member`).
- **Version numbers:** ntdsutil raises versions by 100000 above the *backup's*. A second restore from the same backup
  therefore loses against changes made after the first. `verinc` takes the increase; the product has to compute it from
  the live version numbers.
- **The DC's own password** may have changed since the backup: once, and three times, worked, also with a reboot right
  after the swap (no cached tickets). No check needed, a note at most.
- **Reboot after the swap** (NTDS never started by us) and **reboot with the flag and the old database** both come up
  clean with a new invocation ID. After such a reboot the DC refuses sign-ins for about a minute (first sync).
- **Rollback** (flag set, old database started): clean, new invocation ID, flag consumed by NTDS.
- **ntdsutil ends with 0 even if it restored nothing**, and its output is localized. It writes
  `ar_<time>_objects.txt` into its working directory; success is judged by that list and by LDAP afterwards.
- **Unreplicated changes** can be read over LDAP: the partner's `msDS-NCReplCursors` against this DC's objects with a
  higher `uSNChanged` whose `msDS-ReplAttributeMetaData` names this DC as the origin. Replicated-in changes also raise
  the USN, so the USN alone is not enough.
- No event 2095, 2103 or 1988 in any run; replication 0 of 5 failed both ways.
- **Naming the objects to ntdsutil:** a DN with an umlaut on the command line is garbled (ANSI bytes read as OEM), still
  with exit code 0. `restore subtree "<GUID=…>"` works for every name, so only GUIDs are passed. The object list is
  UTF-16 with a line `objectGUID;DN` per object: checked before NTDS starts, while the old database can still go back.

### RID pool

Checked afterwards on the lab DC, because old RIDs from the backup would mean duplicate SIDs: each of the seven exchanges
(invocation ID changed, event 1109) also discarded the DC's RID pool (event 16654), and about 30 s later the DC had a new
pool from the RID master (events 16647, 16648). The product has to do nothing. Until the RID master answers, the DC cannot
create accounts.

## Live test of the product (2026-12-22)

H26 to H30 of the lab runbook passed on dc2 with a test OU (7 objects, a deleted nested OU, a changed password, removed
memberships, a new user). AD DS was stopped for 6 s; everything outside the OU kept its later state. What it found, all
fixed:

- `isDeleted` was not read, so deleted accounts counted as present and a logon name taken since was not noticed.
- Replication was looked at once, while it still ran, so every restore ended with a warning. The agent now waits up to
  two minutes.
- LDAP tried for minutes to log on to a domain controller that did not answer. A TCP connection with a limit of 10 s
  comes first.
- `ntdsutil` survives the end of the agent and could hold the database open. The restarted agent ends it first.
- After a restore that was taken back, the partner fetches the DC's new invocation ID only with its next replication of
  the configuration partition. It no longer counts as an unreplicated change.
- An attribute that was set and cleared before the backup is cleared again: its metadata is in the backup. Only
  attributes never set before keep their new value.
