# German manual — Shaping Notes

## Scope

The user manual, page help, glossary and tour in German, next to the English ones. Each user chooses the manual's
language under **Your Account**. The console itself stays English; translating its strings is a later phase.

## Decisions

- **Asked for** by the user on 2026-12-07 ("ja" to a German translation of the manual).
- **Language per user** (user, 2026-12-07): a setting under **Your Account**, valid on every device. Not the browser
  language, not only a switch in the help drawer.
- **IT German** (user, 2026-12-07): Backup, Restore, Restore-Point, Job, Repository, Snapshot, Proxy, as the team speaks.
  Console labels stay English in bold, because the console is English.
- **"Sie"** (user, 2026-12-07).
- **Kept in step by a test** (user, 2026-12-07): each German file records the state of the English file it translates,
  and a test fails when the English file has changed since. Every later manual change is written in both languages.
- **Ids stay English:** the console links 107 anchors, the tour matches `data-tour` values and the glossary matches
  `Term` keys by heading id. Translated headings carry their English id as `{#id}`; the loader handles only that
  syntax, not Markdig's generic attributes, so no other attribute can reach the page.
- **A pilot first:** a handful of files are translated and shown to the user before the rest, so that tone and terms
  are settled once.

## Context

- **Visuals:** none. The pictures stay English: they show the console, which is English.
- **References:** the in-app help (`ManualLibrary`, `HelpEndpoints`, `HelpState`), the per-user preferences of the home
  screen and the tour state, the Account page.
- **Product alignment:** the help spec 2026-11-29-1617 planned German as a copy of the manual folder with fallback to
  English; this spec does that and adds what it left open (ids, language choice, sync).

## Standards Applied

- docs/manual-style — the manual's files, front matter and writing rules; gets a German section.
- console/help-and-hints — where explanations go in the console; the Account card follows it.
- Project rules — placeholders only, no vendor names, tests niced.
