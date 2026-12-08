# Plan: Known folders and OneDrive in folder backups; numbers in the server's format

## Context

A folder job lists absolute paths (`C:\Users\<name>\Desktop`). On many computers Desktop, Documents and Pictures are
moved into OneDrive (`C:\Users\<name>\OneDrive - <company>\Desktop`) or to a share, so such a path does not exist and
the run leaves it out with a warning. Seen on 2026-12-08 on a workstation: `…\Desktop` "does not exist". Users must
still be able to back up their desktop, documents and the like without knowing where each profile keeps them.

OneDrive can keep files only online (Files On-Demand): the disk holds a placeholder, the content is in the cloud. The
agent reads files from a shadow copy; what such a read gives for a placeholder is not defined, and it must never pull
content from the cloud.

Session logs mix number formats: `{count:N0}` follows the server's culture ("1.290 file(s)" on a German server), while
the size and seconds helpers format invariantly ("990.4 MB").

## Decisions (user, 2026-12-08)

- **Known folders as checkboxes, for every user profile:** Desktop, Documents, Pictures, Downloads, Music, Videos,
  Favorites. The agent finds each one per profile wherever it is redirected; fixed paths stay possible alongside.
- **Online-only files are left out and counted in the log;** nothing is downloaded. They are in OneDrive already.
- **Numbers follow the server's regional settings,** also inside log lines ("990,4 MB" on a German server).

## Design

### Known folders (agent)

- **Request:** `MachineBackupRequest.KnownFolders` (names above). The server sends it only to an agent with the
  capability `machine-known-folders-v1`; to an older one it logs a warning ("update it") and goes on with the fixed
  folders; with none left the run fails as today ("None of the job's folders is on this computer").
- **Profiles:** `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList`, SIDs of local, domain and Entra ID
  users (`S-1-5-21-…`, `S-1-12-1-…`), not `….bak`, with an existing `ProfileImagePath`.
- **Where a folder is:** the profile's `Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders` (Desktop,
  Personal, My Pictures, `{374DE290-123F-4565-9164-39C4925E467B}`, My Music, My Video, Favorites); missing value: the
  default `<profile>\<name>`.
  - A loaded hive is read under `HKU\<SID>`.
  - A profile not logged on: its `NTUSER.DAT` (with `.LOG1`/`.LOG2`) is copied to the agent's temp folder and opened
    with `RegLoadAppKey`; the user's own file is never loaded, so a logon at that moment is not disturbed.
  - `%USERPROFILE%` is the profile's path; other variables expand as on the computer; a value that stays unexpanded is
    a warning.
- **Classification:** on a share (`\\…`): a warning, left out (not on this computer). Inside one of the profile's
  OneDrive folders (`Software\Microsoft\OneDrive\Accounts\*\UserFolder`): marked "(OneDrive)". Not existing: named in
  the line, no warning.
- **Result:** the resolved folders join the job's fixed folders (case-insensitive, nested ones dropped) and go through
  the existing path: volumes, shadow copies, trees.
- **Log:** one line per profile, for example "Known folders of alice: Desktop C:\Users\alice\OneDrive - Contoso\Desktop
  (OneDrive), Documents …, Music: none." Sent in the snapshot report (`MachineSnapshotReport.KnownFolders`).

### Online-only files (agent)

- **Detection** from the directory listing of the shadow copy: `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` (0x400000),
  `FILE_ATTRIBUTE_RECALL_ON_OPEN` (0x40000) or `FILE_ATTRIBUTE_OFFLINE` (0x1000) on a file.
- **Walk:** such a file is not opened and not in the tree; `FolderTreeCounts` counts files and bytes, with up to three
  example paths.
- **Report:** `POST …/trees/{key}/left-out` after the stream; the server logs "Volume C: 1.234 file(s) (5,6 GB) only
  online in OneDrive are left out (for example …)." An older server answers 404; the agent ignores it.
- **Restore:** nothing new; those files are not in the restore point, OneDrive brings them back.

### Server and console

- `ComputerBackupSettings.KnownFolders` (newline-separated), migration; `ComputerBackupSettingsDto.KnownFolders`;
  a folder job needs a fixed folder or a known folder.
- **Job editor**, under **Folders, file by file**: checkboxes "Known folders of every user profile, also when moved to
  OneDrive" and **Further folders, one per line**; the summary names both.

### Numbers in the server's format

- Human-readable sizes, seconds, percentages and ratios built in the server process switch from
  `CultureInfo.InvariantCulture` to `CultureInfo.CurrentCulture` (`VmBackupTask.Format`, `MetricsText`, data path
  bottleneck, guest processing and snapshot seconds, Xen/vSphere/Kubernetes/instant recovery size helpers).
- Machine formats stay invariant (URLs, XML, quantities, names, ids, protocol fields, fixed-format dates).
- Lines written on proxies and agents keep their own format.

## Tasks

1. **Save spec documentation** (this folder), roadmap line.
2. **Numbers:** the sweep, a test with de-DE.
3. **Agent:** known-folder resolution (logic in `Agent.Core`, registry in `Agent`), online-only skip and counts, the
   left-out report, capability.
4. **Server and console:** settings, migration, request, log lines, editor; fake agent and API tests; Web test.
5. **Docs:** manual (`backup-jobs.md`, `computers.md`, page help of the job editor) in English and German; runbook rows.
6. **Full suite, deploy when idle, live:**
   - lab SQL server: a known-folder job; a second profile not logged on with Documents redirected; a file with the
     offline attribute (`attrib +O`) left out and counted;
   - the user's workstation (allowed 2026-12-08): Desktop and Documents found in OneDrive, online-only files counted,
     nothing downloaded.

## Verification

- Unit tests: resolution (redirected, default, share, OneDrive, unexpanded, nested), the walk with online-only files,
  sizes and seconds under de-DE.
- API tests with the fake agent: known folders requested and logged, the left-out line, an older agent's warning,
  settings round trip.
- Live as in task 6; full suite green.
