# Plan: User manual and context help in the console

## Context

The user asked on 2026-11-29 for a complete manual inside the app, plus context help and hints. As in Inventory (the sister project of the same author, MIT), it should be uniform and written for the people who use the console:
- administrators;
- backup operators (the Operator role);
- restore operators;
- SQL publishers (users who only have the SQL publisher role on object groups).

What exists today:
- The only manual is `docs/admin-guide.md` (2106 lines). It is accurate, but most of it describes how things work inside the product: XAPI calls, config keys, lab measurements, spec ids. Gaps: there is no XCP-ng pool chapter, no "create a backup job", no Jobs or History page, no plain VM restore, no directory repository and no SQL publisher steps. It also has outdated names and passages; examples are "Advanced" in the job editor, "Sessions" for the History page, and "all users are administrators".
- The console links to no documentation at all; the only link is the API reference. Four places mention the "admin guide" without a link.
- There is no onboarding, no help panel and no glossary.
- Field explanations use six patterns:
  - HelperText on about 1 in 4 fields;
  - hints inside labels;
  - `help-text` captions;
  - Info alerts;
  - `title=` tooltips;
  - plain paragraphs.
- Empty lists are shown in three styles.
- Names drift between menu and page titles, e.g. "Repositories" vs "Backup Repositories".

Inventory has the model to follow:
- a help drawer per page (`HelpTopics.cs`: intro, tips, link into the README);
- its own tour script (`wwwroot/js/tour.js`, 103 lines, MIT, same author);
- a "Getting started" card;
- HelperText as the convention;
- tests that every menu entry has a tour stop.

Its README links only work with access to the repo, and ours is private. So our manual lives in the app.

## Decisions (user, 2026-11-29)

- **Language:** English like the console, built so that German can be added later.
  - All end-user prose is in Markdown files: manual, page help, glossary and tour. A translation will be a copy of those files.
  - The loader takes a language with fallback to English from the start.
  - Translating the UI strings themselves comes later, in its own phase.
- **One source:** the manual is Markdown in the repo (`docs/manual/`), built into the server and rendered in the app under `/help`, searchable and always matching the server version.
  - `docs/admin-guide.md` is absorbed into it.
  - Developer material stays in `docs/` but leaves the manual: internals, lab runbook, tape format, history rewrite.
- **All four parts of the context help:**
  1. a help drawer per page;
  2. uniform hints on fields, with glossary terms;
  3. getting started and empty states;
  4. a guided tour.

## Design defaults (mine, stated in the spec)

- **Audiences:**
  - Chapters carry their audience in their front matter.
  - The help start page and the drawer show the reader what their role can do.
  - Each role has its own "Getting started as …" chapter.
- **No screenshots in the first version.** The manual opens next to the live page; screenshots go stale and risk internal names. A later phase could generate them with Playwright against a demo instance.
- **Help is for signed-in users** (`/api/help/*` is SignedIn). The files read fine on GitHub too, for installation before the server runs.
- **Markdig** (BSD-2-Clause) on the server. Raw HTML is off (`DisableHtml`), auto identifiers are GitHub style, so anchors are the same in the app and on GitHub. Recorded in THIRD-PARTY-NOTICES.
- **No custom Markdown syntax.** Structure comes from front matter (`key: value`, lists as `[a, b]`) and headings.

## Design

### Content layout (`docs/manual/`)
- `index.md` and chapters `<slug>.md`. Front matter: `title`, `audience` (administrator, operator, restore-operator, sql-publisher, everyone), `group`, `order`.
- **Groups:**
  - Start here: concepts, getting started, roles.
  - Back up: sources (XCP-ng pools, vCenter, Kubernetes, computers), guest agents and credentials, backup jobs, copy jobs, tape, history and sessions, home and monitoring.
  - Restore: VM, instant recovery, files, SQL Server, Active Directory, Kubernetes, from tape, computers.
  - SQL publishers: publish, connect, unpublish, export.
  - Administration: repositories (directory, on proxies, S3, scale-out), proxies, storage systems, users, roles and object groups, sign-in, API tokens, settings, audit, Prometheus, the server's own data and key, updating.
  - Installation and reference: requirements, installation, ports, permissions (XAPI, vCenter, Kubernetes RBAC), troubleshooting.
- `glossary.md`:
  - Each `## Term` is short: CBT, NBD, restore point, chain, extent, proxy, repository, session, …
  - Its first paragraph is the tooltip text, the rest is the detail.
- `pages/<key>.md`: one per console page.
  - Front matter `title`, `routes: [...]`, written exactly like the `@page` templates, and `manual: chapter#anchor`.
  - Body: an intro paragraph, then sections `## Everyone`, `## Restore operator`, `## Operator`, `## Administrator`, `## SQL publisher` with bullet tips.
- `tour.md`: one `##` per step. The heading's auto id equals the element's `data-tour` value. File order is tour order.
- Internal links are written as `[text](other-chapter.md#anchor)` and rewritten to `/help/other-chapter#anchor` when rendered. They work on GitHub and in the app.
- Menu paths are written in bold as the console shows them (**Backup Infrastructure → Repositories**). There are no links into console pages.

### Server (`src/Backdafuckup.Server/Help/`)
- **`ManualLibrary` (singleton):**
  - reads `docs/manual/**` as EmbeddedResource (linked in the csproj);
  - parses front matter;
  - renders chapters with Markdig: anchors, link rewrite, table of contents of `##`/`###`;
  - builds page topics (tips per role), glossary entries, tour steps and a section-level search index.
  - It is language-aware (`de/` folder with fallback to English), with only `en` for now.
- **Endpoints**, all `SignedIn`, entries in `Security/EndpointRoles.cs`:
  - `GET /api/help/bundle`: table of contents with audiences, page topics, glossary and tour, cached per server version.
  - `GET /api/help/chapters/{slug}`: HTML, headings, audience.
  - `GET /api/help/search?q=`: chapter, anchor, title, snippet.
  - `GET` and `PUT /api/help/tour`: has the user seen the tour; a user preference, as `UserPreferences` stores the home layout (`Home/HomeLayouts.cs`).
  - `GET /api/help/getting-started` and `PUT` (administrators): steps with their state. Done comes from the catalog; manual marks and "hidden" are stored as a global setting (`Settings`, like the default home layout).
- **DTOs** in `src/Backdafuckup.Contracts/Help.cs`.

### Console (`src/Backdafuckup.Web`)
- **`HelpState` (scoped service):**
  - loads the bundle once;
  - matches the current path to a topic: segment matcher, where `{...}` matches one segment;
  - opens the drawer at a topic, a chapter#anchor or a glossary term.
- **Help drawer:** a `MudDrawer` on the right (Anchor.End) in `Layout/MainLayout.razor`, opened by a "?" in the app bar (left of the version) and F1. It shows:
  - the title and intro of the page;
  - the tips of the reader's roles (Everyone plus each role they hold, globally, on groups, or SQL publisher);
  - "Read more" with the chapter section shown in the drawer and "Open full page";
  - search in the manual;
  - "Take the tour".
- **`/help` and `/help/{slug}` page:**
  - table of contents on the left, grouped, with audience chips and "for your role" first;
  - search;
  - the chapter with "On this page".
  - It is in all three menu variants (full, ScopedOnly, SqlOnly).
- **Components:**
  - `ManualLink` ("Learn more", opens the drawer at chapter#anchor): it replaces the four "admin guide" mentions and goes into wizard steps and Info alerts.
  - `Term` (dotted underline, tooltip with the glossary's first paragraph, click opens the entry).
  - `EmptyState` (icon, sentence, action button behind RoleGate, ManualLink): replaces the three styles.
  - `Hint` (Info alert with an optional ManualLink): the one style for notes about a whole step.
- **`PageHeader`:**
  - renders its title as `h1` (with the same look), so `FocusOnNavigate Selector="h1"` works;
  - FileBrowser and SqlBrowser get a PageHeader.
- **Tour:**
  - `wwwroot/js/tour.js` ported from Inventory, with credit in the file. Mask, bubble with `textContent`, keyboard, steps whose element is not visible are skipped (role-hidden menu entries).
  - `data-tour` on every MudNavLink, on the help button and on Home's cards.
  - Started once per user after the first sign-in (server flag), and from the drawer.
- **Getting started:** a new Home card `getting-started` (`HomeCards` in `src/Backdafuckup.Contracts/Home.cs`), shown first for administrators while incomplete. Steps:
  - add a repository;
  - connect a source (pool, vCenter, cluster or computer);
  - credentials for guest processing (optional);
  - create a backup job;
  - first successful backup;
  - test a restore;
  - add users or sign-in (optional);
  - save the server's key.
  - Each step links to its page and chapter. A step without a signal from the catalog can be marked done by hand.

### Uniform hints (standard `agent-os/standards/console/help-and-hints.md`, plus `docs/manual-style.md`)
- **Field:**
  - A field that is not self-explanatory gets one HelperText sentence.
  - The label carries only the name and the unit, "(GiB)".
  - Write "Empty: …" and "0: no limit"; never "0 =" or "e.g." in the label.
  - The password rule is worded the same everywhere.
- **Note about a whole step:** `Hint`. A risk: Warning alert. An icon button: MudTooltip plus aria-label. Not allowed: the role: RoleGate, as today.
- **A term a user may not know:** `Term`.
- **Titles:** page titles equal their menu label. Title Case for menu and page titles, sentence case for everything else. This fixes the drift: Backup Repositories, API tokens, SQL Server, Virtualization Pools, New copy job.
- **Manual style:**
  - written for the reader's task, imperative, short sentences;
  - each chapter starts with who and what is needed;
  - UI names in bold exactly as in the console;
  - no implementation details, spec ids, lab results or "before this version". Config keys only in the reference chapter.
  - examples only with documentation addresses (RFC 5737) and names (`example.com`, `.example`).

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-11-29-<HHMM>-in-app-help/`, with the time at saving:
- `plan.md`;
- `shape.md`: scope, the decisions, Inventory as reference, the inventory of today's console and guide from the exploration;
- `standards.md`: the two new standards, plus security (help endpoints SignedIn, Markdown without raw HTML) and the placeholder rules;
- `references.md`:
  - Inventory's `HelpTopics.cs`, `GuidedTour.cs`, `tour.js`, `GettingStarted.razor`, `HelpTopicsTests.cs`, `GuidedTourTests.cs`;
  - our `PageHeader`, `RoleGate`/`RoleNeeds`, `HomeLayouts`, `EndpointRoles`, `NavMenu`, `MainLayout`.

Add both standards to `agent-os/standards/index.yml`. Roadmap: "In-app manual and context help, in progress". Commit.

### Task 2: P1, the help system
- `ManualLibrary`, endpoints, DTOs, `HelpState`, drawer, `/help` page, `ManualLink`, `Term`, `EmptyState`, `Hint`, the PageHeader h1, the menu entry.
- Seed content: index, glossary skeleton, page help for Home, Jobs and Backups.
- **Tests:**
  - Unit: front matter, anchors, link rewrite, search, tips per role, path matcher.
  - Integration: endpoints and roles; the `EndpointRoles` test stays green.
  - bUnit: the drawer per route and role, Term, EmptyState.
  - Content checks that run on every build:
    - every link `x.md#a` resolves;
    - every `manual:` and every `ManualLink`/`Term` key used in Razor exists (Razor scanned by regex);
    - every IPv4 address in the manual is a documentation address and every host name ends in `.example`/`example.com`/`example.local`. These are generic rules, with no internal names in the test.
- Deploy.

### Task 3: P2, the manual
- Write all chapters following the outline. The admin guide's content is rewritten for the task. Internals go to `docs/internals.md` (developer reference), so nothing is lost.
- Fill the gaps: XCP-ng pools, jobs, history, plain VM restore, directory repository, credentials, inventory, verify, SQL publisher steps, the server's own updates, VM troubleshooting.
- Correct the outdated passages.
- Check against each page's Razor file. Chapters can be drafted in parallel by area, then one consistency pass.
- Remove `docs/admin-guide.md` and update the links: README, `docs/lab-runbook.md` anchors, `deploy/monitoring/README.md`, `LabTests.cs` comment. Move `defender.md` into the manual.
- Test: every chapter has front matter, an audience and at least one page or group.
- Deploy.

### Task 4: P3, page help, glossary, hints
- `pages/*.md` for every page. Test: the set of all `@page` templates (reflection over `RouteAttribute` in the Web assembly, without `/not-found`) equals the union of the topics' `routes`.
- The glossary is complete; `Term` goes on the key terms in pages and wizards.
- **Hint sweep over every form** (about 427 fields; JobEditor, RestoreWizard, AddPoolWizard, repository dialog, Tape, … first). Hints move out of labels into HelperText, notes into `Hint`, `title=` explanations into MudTooltip; title drift is fixed.
- Regex test over `.razor`: labels without "0 =", "0:" or "e.g."; no `help-text` captions left.
- Deploy.

### Task 5: P4, getting started and empty states
- Endpoint, Home card, `EmptyState` on every list. A button only where the role may act.
- bUnit: card steps done / not done / hidden, empty states per role.
- Deploy.

### Task 6: P5, the guided tour
- `tour.js`, `tour.md`, `data-tour` attributes, server flag, start after the first sign-in and from the drawer.
- Test like Inventory's: every MudNavLink has a unique `data-tour` with a step, and the steps follow menu order. bUnit for the start-once logic.
- Deploy.

### Task 7: Review on the test server
- Playwright walk through every page as administrator, operator, restore operator and SQL publisher (lab users of the RBAC test OU). Check per role: the drawer's tips, the tour, getting started and empty states.
- Read the manual against the console. Runbook rows, then commit and deploy.

Each task:
- full test suite green;
- commit;
- deploy on the test server after checking for running sessions;
- nothing pushed.

## Verification

- **Unit and content checks:**
  - library, links and anchors, routes against topics, Razor keys, documentation addresses, tour against menu;
  - the hint regex test.
- **Integration:** `/api/help/*` with each role, the getting-started state from a seeded catalog, the tour flag.
- **bUnit:** drawer, Term, EmptyState, getting-started card, tour start.
- **Live:** Playwright as the four roles on the test server, screenshots of drawer, `/help`, tour and card. The manual opens at the right section from every ManualLink.
