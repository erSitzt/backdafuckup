# Plan: German user manual, chosen per user

## Context

The user manual (`docs/manual`, about 74,000 words in 44 files, plus 37 page-help files of about 7,000 words, the
glossary and the tour) is English, like the console. The user asked for a German version (2026-12-07, "ja"). The help
spec 2026-11-29-1617 prepared this: `ManualLibrary.For(lang)` merges a `docs/manual/de/` folder file by file, with English
where a file is missing. Nothing more exists yet:
- the console never passes a language;
- heading ids come from the heading text only (Markdig AutoIdentifiers);
- page help maps audiences by the English heading text (`HelpAudiences.FromHeading`);
- all tests check English only.

The console links 107 anchors into the manual (`ManualLink`, `Hint`, `EmptyState`, the getting-started steps). Tour
stops are matched to `data-tour` attributes by heading id, and glossary terms by heading id. Translated headings must
therefore keep the English ids.

## Decisions (user, 2026-12-07)

- **Language choice:** a setting per user, under **Your Account**. It applies on every device. Default: English.
- **Terms:** IT German, as the team speaks: Backup, Restore, Restore-Point, Job, Repository, Snapshot, Proxy.
  Console labels stay English in bold, exactly as the console shows them (**Backup Jobs → New job**). The console
  itself stays English.
- **Address:** "Sie".
- **Kept in step by a test:**
  - Each German file records which state of its English file it translates.
  - When the English file changes, a test fails until the German file follows.
  - From now on every manual change is written in both languages.

## Design

### Explicit heading ids
- A heading may end with `{#id}` (lower case, digits, hyphens). The loader strips it and uses that id instead of the
  generated one.
- This is a small step right after `Markdown.Parse` in `ManualLibrary.cs`, before any id is read. Markdig's
  `UseGenericAttributes` is not used: it would allow any attribute, against "no raw HTML".
- In translations every heading of level 2 and below carries `{#id}` with the English id.
- Page help maps audiences by heading id (`everyone`, `operator`, `administrator`, `restore-operator`, `sql-publisher`),
  not by English text (`Contracts/Help.cs`).

### Sync marker
- Every German file has `translated-from: <first 12 hex digits of the SHA-256 of the English file, LF line ends>` in its
  front matter.
- `tour.md` gets front matter in the German version only; the loader accepts front matter there.
- The loader ignores the key; the tests use it.

### Labels that come from code
- **Audiences and groups:** the table-of-contents group names and the audience labels (`HelpGroups.Display`,
  `HelpAudiences.Display`) get German forms, picked by the manual's language. The bundle carries them, so the console
  shows what the manual's language says.
- **Page-help sections:** the drawer shows each section's own heading from the file.
- **Stays English:** all other console strings ("Contents", "Read more", the getting-started step titles). The UI
  strings are a phase of their own.

### Per-user language
- **Storage:** the preference key `help.language` in `UserPreferences`, JSON `{"language":"de"}`, like the tour state
  (`HelpEndpoints.cs:59-95`).
- **API:**
  - `GET /api/help/language` returns the caller's language and the languages the manual has (code and native name:
    English, Deutsch).
  - `PUT /api/help/language` checks the language against `ManualLibrary.Languages`.
  - Role: every signed-in user, like `/api/help/tour` (an `EndpointRoles` entry).
- **Console:**
  - `HelpState` reads the language once and passes `lang=` on `bundle`, `chapters` and `search`.
  - A new `SetLanguageAsync` clears the bundle and the chapter cache and loads again.
  - **Your Account** gets a card "Manual language" with a select. It saves and switches at once.
- **API callers** without `lang` keep getting English, as today.

### Tests (Server.Tests, `ManualContentTests` and `ManualLibraryTests`)
- `{#id}` sets the id and is stripped from the title. Page help maps by id.
- **Per language in `ManualLibrary.Languages`:**
  - no `Problems`;
  - every console link, `Term`, getting-started target and tour stop resolves.
- **Per German file:**
  - same front matter values as the English one, apart from `translated-from`;
  - the same sequence of heading ids;
  - the same link targets and pictures.
- **Sync:**
  - every English file has a German one;
  - its `translated-from` matches the English file's current hash;
  - the failure message names the file and the new hash.
- **Existing checks also run over `de/`:** documentation addresses only, no vendor names.
- **Language preference API:** get, put, an unknown language refused, a bundle with `lang=de`.
- **Web.Tests:** the Account card saves and switches; `HelpState` passes `lang`.

### Docs
- **`docs/manual-style.md`:** a section "German" with:
  - placement and ids;
  - `translated-from`, and how to update it;
  - "Sie";
  - the term table below;
  - console labels in English bold;
  - alert keywords (`[!NOTE]`) and code unchanged.
- **Manual chapters:** `getting-started` or `settings` names the setting.
- **README:** one line pointing to the German manual.

### Term table (in the style guide)
- **Backup:**
  - backup → Backup (das), back up → sichern;
  - backup job → Backup-Job, copy job → Copy-Job, tape job → Tape-Job.
- **Restore:**
  - restore → Restore (der), wiederherstellen;
  - restore point → Restore-Point;
  - file-level restore → Datei-Restore;
  - instant recovery → Instant Recovery.
- **Storage:**
  - repository → Repository (das; Plural Repositories);
  - scale-out repository → Scale-out-Repository; extent → Extent.
- **Backup mechanics:**
  - snapshot → Snapshot; shadow copy → Schattenkopie;
  - chain → Kette; full → Vollbackup; incremental → inkrementell; active full → Active Full;
  - retention → Aufbewahrung;
  - change tracking (CBT) → Änderungsverfolgung (CBT);
  - application-/crash-consistent → anwendungs-/absturzkonsistent.
- **Agents and access:**
  - guest agent → Gast-Agent; guest processing → Gastverarbeitung;
  - credentials → Zugangsdaten; key ring → Schlüsselbund;
  - object group → Objektgruppe.
- **Unchanged:** proxy, session, pool, host, datastore, namespace, tape → Proxy, Session, Pool, Host, Datastore,
  Namespace, Tape.
- **Other:**
  - catch-up → Nachholsicherung; schedule → Zeitplan;
  - role names stay as the console shows them (Administrator, Operator, Restore operator, SQL publisher).

## Tasks

### Task 1: Save spec documentation
`agent-os/specs/2026-12-07-<HHMM>-german-manual/` with:
- `plan.md`, `shape.md`;
- `standards.md`: `docs/manual-style`, `console/help-and-hints`, project rules;
- `references.md`: `ManualLibrary.cs`, `HelpEndpoints.cs`, `HelpState.cs`, `HomeLayouts.cs` for preferences, `Account.razor`,
  and the help spec 2026-11-29-1617.

Also a roadmap item. Commit.

### Task 2: P1, tooling and a pilot
- **Tooling:** explicit ids, page help by id, `translated-from`, German group and audience labels, the language API and
  preference, `HelpState` with `lang`, the Account card, all tests above. The completeness test stays off until P2.
- **Pilot:** `de/index.md`, `glossary.md`, `tour.md`, `getting-started.md`, `backup-jobs.md`, `pages/jobs.md`,
  `pages/job-editor.md`.
- **Checkpoint:** I show you the pilot (text and a screenshot of the help drawer) and wait for your OK on tone and
  terms before the rest.
- Full suite, commit, deploy when idle.

### Task 3: P2, the rest of the translation
- **Who:** five parallel subagents, batched by chapter group (start/reference, back-up, restore, administration plus SQL,
  page help).
- **Each gets:** the style section, the term table, the pilot as a model and the rules (ids, `translated-from`, links,
  pictures, alerts, placeholders, no vendor names).
- **Afterwards:**
  - I run the structure tests and fix what they find;
  - I read samples of every batch for terms and tone;
  - I switch the completeness test on.
- Full suite, scan for internal names, commit, deploy when idle.

### Task 4: Live check and wrap-up
- **On the test installation:**
  - `GET /api/help/bundle?lang=de` (German titles, the 107 anchors resolve);
  - in the browser, **Your Account → Manual language → Deutsch**, then help drawer, chapter, search and tour stops in
    German;
  - then back to English.
- Runbook rows (M section), roadmap "done", memory. Nothing pushed.

## Verification
- **Unit and integration tests:**
  - ids, sync, structure equality, links and terms resolving per language;
  - the preference API;
  - the Account card.
- **Full suite green**, niced through `scripts/test.sh`.
- **Live:**
  - the German manual in the console with every console link landing on its section;
  - the English manual unchanged for users without the setting and for API calls without `lang`.
