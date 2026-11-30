# Plan: Product screenshots for the README and the manual

## Task 1: Save spec documentation

This folder: `plan.md`, `shape.md`, `standards.md`, `references.md`, later `status.md`. Roadmap entry. Commit.

## Task 2: Demo instance (`tests/Backdafuckup.Demo`)

- Console app referencing the server and `Backdafuckup.Testing`. It starts PostgreSQL in a container (Testcontainers)
  and hosts the server through `WebApplicationFactory<Program>` with `UseKestrel(port)`, over plain HTTP on
  localhost, with the fakes wired in as in the integration harness:
  - XCP-ng pool, vCenter and Kubernetes cluster (fakes renamed to the demo company's names);
  - a tape library;
  - free space of the repositories' volumes.
- **Setup through the API:**
  - the administrator and users per role;
  - credentials;
  - pool, vCenter and cluster;
  - repositories (directory, scale-out, S3 on the fake object store);
  - backup, copy and tape jobs;
  - object groups and scoped roles;
  - settings.
- **History written into the catalog:**
  - 14 days of sessions, with tasks, metrics, data paths, per-second samples and log lines;
  - restore points by job and VM, under each job's retention;
  - repository space samples;
  - SQL databases with backups;
  - the agents of computers.
  - Mostly successes, a few warnings, one failure with a believable reason.
- **Modes:** `--serve` keeps it running and prints the URL and sign-in; `--ready-file` writes a file when it is ready
  (for the screenshot script).
- Fictional names only (`example.com`, `.example`, documentation addresses).

## Task 3: Screenshot script

- `scripts/screenshots.sh`: builds and starts the demo, waits for it to be ready, then runs `scripts/screenshots/shoot.py`
  in the Playwright image (`--network host`). The pictures go to `docs/manual/images/`; the demo stops afterwards.
- `shots.py`: one entry per picture: name, path, viewport, what to do first (open a dialog, the help drawer, a wizard
  step), what to wait for. The tour is switched off for the demo user.
- After each run, check that no text in the pictures' pages matches an address outside the documentation ranges (a
  guard in the script, on the page text).

## Task 4: Pictures in the console's manual

- `ManualLibrary`: image links `images/<name>` become `/api/help/images/<name>`; the files are embedded like the
  Markdown.
- `GET /api/help/images/{name}` (SignedIn, PNG only, cache header).
- CSS: pictures fit the drawer and the page, with a light border.
- Tests: every picture a chapter links exists and has alt text; every picture in the folder is used by a chapter or the
  README; the endpoint serves one and refuses names outside the folder.

## Task 5: Pictures in the manual, README rewrite

- Chapters: home, backup-jobs, restore-vm (wizard), history (session with data path), repositories, sql-server or
  sql-publishing, tape, your-role (help drawer), getting-started.
- README: what it is, the gallery (Home, job editor, session with data path, restore wizard, repositories, SQL Server,
  Kubernetes, tape, roles, help), features by area as they are today, status, quick start, docs, license.

## Task 6: Check and deploy

- Full test suite; look at every picture.
- Deploy to the test server, check that the console's manual shows the pictures. Commit; nothing pushed.
