# In-App Manual and Context Help — Shaping Notes

## Scope

A complete user manual inside the console, plus context help and hints that are uniform and written for the people who
use it: administrators, backup operators (role Operator), restore operators and SQL publishers (users with only the SQL
publisher role on object groups).

Four parts of context help:
1. a help drawer per page: what the page is for, what the reader's role can do there, a link into the manual;
2. uniform hints on form fields, and glossary terms with a tooltip;
3. a getting-started card on Home and empty states that say what to do next;
4. a guided tour through the menu and the main pages.

## Why

- `docs/admin-guide.md` (2106 lines) is the only manual. It is accurate, but most of it explains how things work inside
  (XAPI calls, config keys, lab measurements, spec ids). Gaps: no chapter on adding an XCP-ng pool, creating a backup job,
  the Jobs or History pages, a plain VM restore, a directory repository, or the steps of a SQL publisher. Some names and
  passages are outdated ("Advanced" in the job editor, "Sessions" for History, "all users are administrators").
- The console links to no documentation except the API reference; four places mention "the admin guide" without a link.
- No onboarding: after the setup an administrator lands on an empty Home.
- Field explanations use six patterns (HelperText on about one field in four, hints in labels, `help-text` captions,
  Info alerts, `title=` tooltips, plain paragraphs); empty lists use three; titles drift from their menu labels.

## Decisions by the user (2026-11-29)

| Topic | Decision |
|---|---|
| Request | "analog zu inventory bzw generell eine voll umfängliche doku in der app schreiben und kontext sensitive hilfe und hinweise, einheitlich und auf den enduser ausgerichtet (admins/backup operatoren/publishing user)" |
| Language | English like the console, German later: all end-user prose in Markdown files so that a translation is a copy; the UI strings follow in their own phase. |
| Where | In the app, one source: Markdown in the repo (`docs/manual/`), built into the server, rendered under `/help`, searchable, matching the server version. The admin guide is absorbed; developer material stays in `docs/` outside the manual. |
| Parts | All four: help drawer per page, field hints and glossary terms, getting started and empty states, guided tour. |

## Decisions taken while shaping (defaults, to be revised on request)

- Chapters name their audience in front matter; the help start page and the drawer put what the reader's role can do
  first; each role has a "Getting started as …" chapter.
- No screenshots in the first version (they go stale and risk real names); the manual opens next to the live page.
- `/api/help/*` needs a signed-in user. The files read fine on GitHub too, for installing before a server runs.
- Markdig on the server, raw HTML off, GitHub-style heading ids so anchors are the same in the app and on GitHub.
- No custom Markdown syntax: structure from front matter and headings only.
- The tour starts once per user after the first sign-in (a user preference on the server, not browser storage, so a
  second browser does not show it again), and from the drawer.
- Getting started is for administrators; its manual marks and "hidden" are global settings, because the setup is shared.

## Context

- **Reference:** Inventory, the sister project of the same author (MIT): help topics per page in C#, a 103-line tour
  script of its own, a getting-started card, HelperText as the convention, tests that every menu entry has a tour stop.
  Its help links into a README on GitHub, which needs access to the repository; ours is private, so our manual is served
  by the server.
- **Today's console:** 37 pages, about 427 form fields, a right-hand drawer does not exist yet, the app bar ends with the
  sign-out button, `PageHeader` renders the title as an h5 while `FocusOnNavigate` looks for an h1.
- **Visuals:** none.
- **Product alignment:** the mission asks for "an easy-to-use UI on par with Veeam … kept as simple as possible" for
  admins who switch from other products; a manual and help in the console serve that directly.

## Standards applied

- `console/help-and-hints` (new): where each kind of explanation goes in the console.
- `docs/manual-style.md` (new): how manual chapters, page help, glossary and tour are written.
- The conventions of the earlier specs (see `standards.md`).
