# Plan: Authoritative restore of AD objects through the agent (spec 2026-12-22-1044-ad-authoritative-restore)

## Context

LDAP cannot write a password from a backup. A user whose password was changed, or an account deleted without the
Recycle Bin, therefore comes back today with a new password. An authoritative restore brings the original one back,
and whole OUs in one go.

The spike of 2026-12-21 (`2026-12-21-1500-ad-follow-ups/shape.md`) proved it on lab dc2 without a VM restore: the DC's
own IFM copy put in place with AD DS stopped, flagged as restored, then ntdsutil. AD DS was down for 34 s and there
was no USN rollback.

**Correction to the spike's proposal:** objects past the tombstone lifetime do not come back this way, because the
backup itself must be younger than that lifetime.

**User decisions (2026-12-22)**
- **Scope:** objects and whole OUs of the domain partition.
- **Checks:** strict, no override. All conditions and risks must be shown to the user clearly and understandably.
- **Only one DC in the domain:** refuse, explain why, and lead to the alternatives.
- **Who:** administrators only.
- **Console:** its own dialog in the AD explorer. No visuals.

## Design

### A. Checks ("Can this be done?")
A read-only agent job `authoritative-check`. Each check gives a state (ok, note, refused), a plain sentence and what
to do. The server runs it when the dialog opens; the agent runs it again right before AD DS stops.

| Check | Refused when |
|---|---|
| Other DCs | the domain has no other writable DC (see below), or none answers |
| Same DC | the backup's NTDS Settings objectGUID is not this DC's, or the DC is read-only |
| Database copy | the restore point holds no ntdsutil (IFM) copy; other copies are not proven |
| Age | the backup is older than the shorter of tombstone and deleted-object lifetime |
| Replication | the last inbound or outbound replication of any partition failed |
| Unreplicated changes | no partner has this DC's newest changes yet (its USN against the partners' up-to-dateness) |
| DC's own password | changed since the backup in a way the spike in task 2 shows to be unsafe |
| Disk space | too little on the database volume for a second database plus reserve |
| Other work | a backup, explore restore or agent update runs on this DC |
| Selection | domain root, system containers, `Domain Controllers`, DC accounts, krbtgt, or another partition |

**One DC only.** The dialog says: the old database would reset the *whole* directory, because no other DC could bring
back what is newer. It names what would be lost, and links to:
- the ordinary restore (objects come back, with a new password);
- the restore of the whole DC VM.

One DC that exists but does not answer is a different message: bring it online first.

### B. What the user is told
The dialog has three parts, in plain language:
1. **What comes back:** the objects, with counts of users, groups and computers, and how many passwords go back.
2. **What happens on the DC:** AD DS, Kerberos and DNS stop there briefly; which FSMO roles pause meanwhile; clients
   use the other DCs.
3. **Risks and limits:**
   - users sign in with their old password again;
   - computers in the selection that changed their password since lose their trust and must be rejoined or reset;
   - attributes set only after the backup, and objects created since in the OU, stay;
   - a change made on this DC in the last seconds before the stop can be lost;
   - it cannot be undone except by another restore.

The user types the **DC's name** to confirm. The button stays off while a check is refused.

### C. The swap on the DC (agent)
`AdAuthoritative` in Agent.Core holds the sequence; Windows calls go behind new members of `IAdEnvironment`.

1. The server copies a **fresh** IFM database (dsamain may have touched the explore's copy) into a protected folder on
   the database volume, checked with SHA-256.
2. Checks again. Journal written (`ad-authoritative.json`) before every step.
3. Stop NTDS, remembering which dependent services ran. Verify that the old database is shut down cleanly.
4. Set `Database restored from backup` **first**: if the machine reboots now, the old database starts safely with a
   new invocation ID.
5. Move the old logs aside, then swap by two renames on the same volume. The time without `ntds.dit` stays minimal,
   because a DC does not boot without it.
6. ntdsutil as a process with a time limit, `restore object` or `restore subtree` per selected top object. Its output
   is localized, so success is judged by step 8.
7. Start NTDS and the services that ran before.
8. Verify by LDAP: new invocation ID, and version numbers of the chosen objects raised.
9. Wait for replication to a partner and check the objects there. Then add group memberships back with the existing
   `AdRestorer` membership code, using the explore's backup directory.
10. Delete the copy, ntdsutil's files and, once replication is healthy, the old database.

**When something fails**
- Before step 7: put the old database back, keep the flag set, start NTDS.
- NTDS does not start: the same, automatically.
- After NTDS ran with the new database: no way back to the old one. The session says what is wrong and what to do.
- Agent crash or reboot: `SweepAtStart` reads the journal first and finishes or rolls back. It must not delete the
  folder holding the old database.
- The server may be unreachable while DNS on that DC is down: the result is kept on disk and sent until accepted.
- Old database kept because replication is not healthy: the session names the folder, and the agent retries.

### D. Server and console
- `POST /explores/{id}/authoritative/check` and `POST /explores/{id}/authoritative`, both administrators only
  (`EndpointRoles`). Capability `ad-authoritative-v1`.
- Its own session kind text and audit entry; step-by-step log with the length of the AD DS outage. No cancel after
  step 3.
- `AdExplorer.razor`: **Restore authoritatively…** next to **Restore…** in the Objects tab, for administrators. The
  dialog becomes its own component `AdAuthoritativeDialog.razor`.
- The explore stays open; `AgentRestarted` must not report the running restore as lost.
- Manual (en + de): `#restore-authoritatively` in `active-directory.md` with when to use which restore, every check
  and risk, and the one-DC case; `pages/ad-explorer.md`; the "A restore never" list.

## Tasks
1. **Save the spec:** plan, shape, standards (`console/help-and-hints`, `docs/manual-style`), references. Roadmap
   entry (local).
2. **Lab spike on dc2** for what the first one left open:
   - subtree restore with nested OUs, a group and memberships;
   - DC's own password changed once and twice since the backup;
   - reading partners' up-to-dateness by LDAP;
   - reboot with the flag set and the old database;
   - the rollback path.
   - Results into shape.md; they decide the password check.
3. **Agent, checks:** protocol, `AdAuthoritative` checks, in-memory tests. Commit.
4. **Agent, swap:** journal, sequence, rollback, recovery at start, persistent result; Windows implementation. Tests
   fail or restart at every step. Commit.
5. **Server:** check and restore endpoints, transfer of the fresh copy, session, audit; integration tests including
   403 and an old agent. Commit.
6. **Console and manual** (en + de); bUnit tests: refused, one DC, notes, confirmation. Commit.
7. **Runbook H26 onwards and live test** through the test instance.
8. **Wrap-up:** full suite, scan, push (with 0c68804), CI including Windows, deploy when idle, memory, roadmap.

## Critical files
- `src/Backdafuckup.Agent.Core/AdJobs.cs`: `AdMounts` (journal, `SweepAtStart`), `AdJobRunner` (posts a result only
  once today).
- `src/Backdafuckup.Agent.Core/AdDirectory.cs` (`IAdEnvironment`), `AdRestorer.cs` (memberships).
- `src/Backdafuckup.Agent/WindowsAdEnvironment.cs`, `WindowsAdIfm.cs` (runs ntdsutil), `AgentInstaller.cs`
  (`ServiceController` waits).
- `src/Backdafuckup.Server/Ad/AdExplores.cs` (`OpenInBackgroundAsync` and `TransferAsync` for the copy,
  `RunRestoreAsync`, `AgentRestarted`), `Api/AdEndpoints.cs`, `Security/EndpointRoles.cs`.
- `src/Backdafuckup.Web/Pages/AdExplorer.razor`; `tests/Backdafuckup.Agent.Tests/InMemoryAd.cs`.

## Verification
- **Agent tests:** each check; order of steps; failure and restart after every step ends with a DC that has a usable
  database; the old database is never deleted before healthy replication.
- **Live, lab dc2, my own test objects only:**
  - a user with a changed password, and a test OU with users, a group and memberships;
  - on dc1 afterwards: password metadata, memberships, no USN rollback events, replication clean both ways;
  - dc2: no database copies left;
  - agent service killed during the swap;
  - refusals: dc1 switched off is **not** done by me; an unreachable partner is simulated on dc2 with a temporary
    firewall rule. The one-DC case is covered by tests only.
- An in-place VM restore of dc2, should it ever be needed as a rescue, only after asking the user.
