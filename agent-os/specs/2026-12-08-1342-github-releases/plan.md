# Plan: GitHub releases with a Windows setup

## Context

backdafuckup has no releases. Installing it means building it from source (`docs/manual/installation.md`) or the
deploy script in `scripts/deploy`, which works from a Linux machine and installs PostgreSQL along the way. The sibling
project erSitzt/inventory builds a signed setup, a ZIP and checksums on every tag and publishes them as a GitHub
release; its server shows when a newer release exists. The user asked for the same (2026-12-08).

## Decisions (user, 2026-12-08)

- **What a release holds:**
  - a Windows setup (Inno Setup), as in inventory;
  - the server as a ZIP (win-x64, with the agent, proxy and mover packages it serves);
  - tape-recover;
  - `SHA256SUMS.txt`.
- **Tags on main:** `main` was brought up to `feat/vsphere` the same day; releases are tagged there.
- **Update check: show only.** The console says that a newer release exists and links to it. The server does not
  update itself: a restart must wait for running sessions, so installing stays a deliberate step.
- **The setup installs PostgreSQL 17** when the server has none, as `scripts/deploy` does today. With a PostgreSQL
  already there, it asks for its superuser password once.
- **Signing with the certificate of inventory.**
  - The user adds the secrets `SIGNING_CERT_PFX` and `SIGNING_CERT_PASSWORD` to this repository.
  - Its public `.cer` is checked in under `installer/signing/`.
  - The workflow refuses any other certificate. Without the secrets, it builds unsigned.
- **Ask before the first tag.** A tag publishes a release.

## Design

### Versions

- The tag `vX.Y.Z` is the version of everything a release holds: server, console, agent (`AGENT_VERSION`), proxy,
  mover, tape agent and tape-recover. The workflow passes it as `-p:Version`.
- **Guard:** the workflow refuses a tag whose `X.Y.Z` differs from `VersionPrefix` in `Directory.Build.props`, or whose
  commit is not on `main`. The repository then always says what was released, and the runbook rows (which name
  `0.3.0 (commit)`) stay true. After a release, `VersionPrefix` moves to the next version.
- **Prereleases:** a tag with a suffix (`v0.4.0-rc1`) becomes a prerelease. The update check does not offer it.
- **Dev builds:** release builds carry the assembly metadata `ReleaseBuild=true`. Other builds show "development build"
  next to the version and do not check for updates.

### Release workflow (`.github/workflows/release.yml`)

- **Trigger:** a pushed tag `v*`, or `workflow_dispatch` with a version for a dry run. A dry run builds everything and
  keeps it as workflow artifacts, but creates no release. Permissions: `contents: write`.
- **Job `packages`** (ubuntu-latest):
  - checks the guard;
  - runs the unit and integration tests as `ci.yml` does;
  - builds `bdfu-vss.dll` (`native/bdfu-vss/build.sh`, Docker);
  - builds the agent package (`scripts/build-agent.sh`, signed with osslsigncode when the secrets exist; the script
    already reads `SIGNING_CERT_PFX`);
  - builds the proxy, mover image, tape agent and tape-recover (linux-x64 and win-x64);
  - uploads all of them as one artifact.
- **Job `windows`** (windows-latest, after `packages`):
  - publishes the server win-x64, self-contained, and puts `agent/`, `proxy/` and `mover/` next to it, as
    `scripts/deploy/update-windows.sh` does;
  - checks the certificate as inventory does (`installer/signing/*.cer`);
  - signs `backdafuckup.exe` and the project's own DLLs (`installer/sign.ps1`: signtool, SHA-256, timestamp);
  - builds the setup (ISCC from Chocolatey if missing) and signs it;
  - writes the ZIP and `SHA256SUMS.txt` (lowercase `hash  name`, as inventory);
  - runs `gh release create` with `--generate-notes`, title "backdafuckup X.Y.Z", and `--prerelease` for a suffix.
- **Files of a release:**
  - `backdafuckup-Setup-X.Y.Z.exe`;
  - `backdafuckup-X.Y.Z-win-x64.zip`;
  - `backdafuckup-tape-agent-X.Y.Z-linux-x64.tar.gz` (with its systemd unit; the server does not serve it);
  - `bdfu-tape-recover-X.Y.Z-linux-x64` and `bdfu-tape-recover-X.Y.Z-win-x64.exe`;
  - `SHA256SUMS.txt`.

### Setup (`installer/backdafuckup.iss`)

- **Basics:**
  - Inno Setup 6 with a fixed `AppId`; installs to `{autopf}\backdafuckup`;
  - admin rights, x64, English and German, `LICENSE`;
  - `SetupLogging`, `CloseApplications=no`.
- **Wizard, fresh install only:**
  - the HTTPS port (default 9555);
  - the catalog database:
    - "Install PostgreSQL 17 on this server" when no `postgresql-*` service exists;
    - otherwise "Use the PostgreSQL on this server", with its superuser password;
  - optional: the NFS firewall rules for instant recovery, with the hosts' addresses (as `install-service.ps1
    -InstantRecoveryFirewall -NfsClients`).
- **PostgreSQL** (`installer/postgres.ps1`, ported from `bdfu_deploy.py postgres`):
  - **Download:** the EDB binaries ZIP 17.x. URL and SHA-256 are pinned in the script; a mismatch stops the setup.
    `/PGZIP=<file>` installs from a ZIP downloaded beforehand, for servers without internet.
  - **Install:**
    - unpacks to `C:\Program Files\PostgreSQL\17`, data in `C:\ProgramData\PostgreSQL\17\data` (NetworkService);
    - `initdb` with scram-sha-256, UTF-8 and locale C, listening on localhost only;
    - `pg_ctl register` as service `postgresql-17` (automatic start).
  - **Passwords:**
    - The superuser password is generated and written to `C:\ProgramData\backdafuckup\postgres-superuser.txt`
      (SYSTEM and Administrators only); the last page names that file.
    - The role and database `backdafuckup` get a generated password, which goes into `appsettings.json`.
  - **Existing PostgreSQL:** only the role and database are created, with the superuser password entered once (not
    stored). Silent: `/PGPASSWORDFILE=<file>`.
- **Fresh install** (no service `backdafuckup`):
  - **Folders:** `C:\ProgramData\backdafuckup` with inheritance off, SYSTEM and Administrators only.
  - **Configuration:** `appsettings.json` only if it is missing (`ConnectionStrings:Catalog`, `Server:HttpsPort`).
  - **Service:**
    - `backdafuckup`, delayed automatic start, LocalSystem;
    - restarts after a failure (10 s, 60 s, 300 s; reset after a day);
    - depends on `postgresql-17` when that service is local.
  - **Firewall:** rule `backdafuckup 9555` (netsh delete+add). `deploy/windows/install-service.ps1` and
    `bdfu_deploy.py` use the same name.
  - **Last page:** where the setup token for the first sign-in is, and a link to open the console (skipped in silent
    mode).
- **Update** (service exists):
  - **Busy check:** before anything stops, the setup asks the running service on `https://localhost:<port>/health/busy`
    (loopback only, plain text). It lists sessions that are running, queued or stopping; running instant recoveries are
    listed apart, as a restart only pauses their disk I/O. A stopped service interrupts nothing.
    (Built 2026-12-08 instead of `backdafuckup.exe --busy`: the installed version has to answer, and a version without
    that argument would start a second server instead.)
  - **Wizard:** a page shows the list with Retry and Cancel; for instant recoveries alone, "Continue anyway". Silent:
    the setup fails with the list in its log, unless `/FORCE`.
  - **Stop:** `sc stop`, then a wait for the process to exit (60 s, then `taskkill`).
  - **Previous version:** copied to `{app}.previous`.
  - **Install:** `[InstallDelete]` empties the program folder (no stale DLLs); ProgramData is not touched. Then
    `sc start`.
  - **Health check:** `https://localhost:<port>/health`, up to 3 minutes. If it fails, the setup offers to restore the
    previous version and names the log folder. A catalog already migrated by the new version is named in that
    message.
- **Uninstall:**
  - stops and deletes the service and the firewall rules;
  - asks whether to delete `C:\ProgramData\backdafuckup` (default No; never in silent mode);
  - never touches PostgreSQL or repositories.
- **Silent:** `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART [/PORT=] [/PGZIP=] [/PGPASSWORDFILE=] [/NOFIREWALL]
  [/NFSCLIENTS=] [/FORCE]`. (No `/PGINSTALL`: the setup installs PostgreSQL exactly when the machine has none and no
  `appsettings.json` names a catalog.)
- **Firewall rule name** (as built): `backdafuckup HTTPS (TCP <port>)`, as `install-service.ps1` names it;
  `bdfu_deploy.py` accepts it next to its older `backdafuckup 9555`.

### Update check (server, show only)

- **The check:** the service `ReleaseCheck`:
  - **Request:** reads `https://api.github.com/repos/{repo}/releases/latest`, with the user agent
    `backdafuckup-update-check`, unauthenticated, through the system's proxy, with a 15 s timeout. The request sends
    nothing else.
  - **Schedule:** every 6 hours, and on "Check now".
  - **Comparison:** compares by SemVer with the running version.
  - **Failures:** a failed check keeps the last result and records the error.
  - **Dev builds:** they do not check.
- **Settings** (catalog, Settings page, new tab **Updates**):
  - "Look for new versions on GitHub" (on);
  - the repository (`erSitzt/backdafuckup`);
  - the last check, "Check now".
- **Console:**
  - **App bar:** for administrators, "Version X.Y.Z available" next to the version, linking to **About**.
  - **About:** the newest release, its date, its notes (Markdown, raw HTML off, as the third-party notices) and
    "Changes and download" (the release page). A failed check shows its error there and nowhere else.
- **API:**
  - `GET /api/about/update` (every signed-in user);
  - `POST /api/about/update/check` (Administrator).

### Docs

- **`installation.md` (EN and DE), "Install on Windows":**
  - first the setup from the release page, with its silent parameters;
  - then building from source, as today;
  - a section "Update" (busy check, restoring the previous version).
- **`settings.md`:** the **Updates** tab, and what the check sends.
- **README:** a "Download" line pointing to the releases.
- **`CONTRIBUTING.md`:** "Releasing": bump `VersionPrefix`, then tag on main and push the tag; the secrets needed; a dry
  run with `workflow_dispatch`.

## Tasks

### Task 1: Save spec documentation

This folder (`plan.md`, `shape.md`, `standards.md`, `references.md`), plus a roadmap item. Commit.

### Task 2: P1, versions and the update check

- **Code:** `ReleaseBuild` metadata, SemVer compare, `ReleaseCheck` with its settings, the API, the app bar chip, the
  **About** section and the **Updates** tab.
- **Tests:**
  - unit: SemVer, parsing a canned GitHub answer, the throttle, disabled, dev build, errors keep the last result;
  - API: settings round trip, check endpoint role;
  - Web: the chip only for administrators and only when newer; the About section.
- **Docs:** EN and DE. Then the full suite, commit, and deploy when idle.

### Task 3: P2, the setup and the workflow

- **Code:**
  - `installer/` with `backdafuckup.iss`, `postgres.ps1`, `sign.ps1` and `signing/`;
  - the `.cer` of inventory's certificate (a public file);
  - `--busy` in the server;
  - `release.yml`, and the firewall rule name aligned in `install-service.ps1`.
- **Tests:** the `--busy` exit codes and output, with the integration test catalog. ISCC compiles in the dry run.
- **Dry run:** a `workflow_dispatch` dry run on GitHub, whose artifacts are checked (files, versions, signatures when the
  secrets exist).

### Task 4: P3, the setup in the lab

On a new lab Windows VM:
- a fresh install with PostgreSQL;
- a first sign-in;
- an update from one dry-run build to a second one: the busy check with a running session, the health check, and a
  provoked failure with the restore;
- an uninstall that keeps ProgramData;
- a silent install.

Runbook rows (new section), roadmap, memory.

Done 2026-12-08 on the lab SQL server (Windows Server 2025, no new VM: creating one needs the user's pool token),
runbook section U. Found and fixed on the way:
- a `[Code]` line starting with `[` ended the section in the compiler;
- PostgreSQL unpacked in the temp folder kept its rights after the move: the service account could not start
  `pg_ctl.exe` ("access denied"); the program folder now gets the rights of Program Files;
- `icacls /inheritance:r … /T` on the data folder left files there without any entry; now the folder's rights, and the
  files inherit them;
- the update's clean-up deletes the uninstall log, so a later uninstall left the empty program folder; `dirifempty`;
- after a failed update and the restore, the app list showed the failed version; exit codes 8 (update did not start)
  and 9 (fresh install did not answer) for software distribution;
- the wizard: clear texts for a wrong port and an empty password, a status text that fits an existing PostgreSQL, a
  summary before **Install**, the finished page (the token only while no user exists; the check box below the text), a
  status text while the server starts, and the uninstall question names the superuser's password;
- PostgreSQL's tools answered in German, garbled by the console code page: `LC_MESSAGES=C`;
- the update check said "see inner exception" for an untrusted certificate (a proxy that inspects HTTPS): now the
  reason;
- a server that `install-service.ps1` put in another folder is updated there (`DefaultDirName` from the service).
The workflow installs Inno Setup 6.7.4 from the publisher's GitHub release, checked by hash, instead of Chocolatey
(which may install a newer major version).

Dry runs on GitHub, 2026-12-08, with the signing secrets set (the certificate in `installer/signing`):
- run 1: the proxy-to-proxy integration test failed on the fast runner: an edge's active time was rounded to a tenth of
  a second and showed 0 for a 24 ms read; now milliseconds (`3165c13`);
- run 2: tests green; the agent's signing step mounted the relative output folder, which docker took for a volume
  name; the folder is now absolute (`de7e3a2`), and a dry run may leave the tests out;
- run 3: green, every program, the agent, the VSS DLL, tape-recover and the setup signed with a timestamp;
  `SHA256SUMS.txt` matches. On a plain Windows Server 2025 in a network without HTTPS inspection (runbook U9) the setup
  downloaded PostgreSQL, but initdb ended with 0xC0000135: the EDB binaries need the Visual C++ runtime, which the lab
  SQL server had from SQL Server; the setup now carries Microsoft's installer for it and runs it only then (`9263f4a`);
- run 4: green; its setup installed the runtime, PostgreSQL and the server in 58 s; first sign-in; the update check
  reached GitHub (no release yet).

### Task 5: The first release

Ask the user, then tag `v0.3.0` on main and push the tag. Check the release page, the checksums, and the update check of
the server on the reference installation (it should say "up to date").

Done 2026-12-08: `v0.3.0` on `df0281c`, released at 22:01 UTC after the full test run. Six files, checksums match,
signed. The setup test VM (dry run 4) offered 0.3.0, took the update in 32 s and then said up to date (runbook U10).
The generated release notes list only the five pull requests; most work went to main directly.

## Verification

- **Tests:** unit and integration tests, and the full suite through `scripts/test.sh`.
- **Dry run:** the workflow builds every file; the setup compiles; `SHA256SUMS.txt` matches the files.
- **Lab:** fresh install, update, restore of the previous version, uninstall and silent install on a lab VM.
- **First release:** the release page holds the files, and the console of an older build shows "Version X.Y.Z
  available".
