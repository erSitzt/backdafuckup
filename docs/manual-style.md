# How the manual is written

The user manual lives in `docs/manual/` as Markdown and is built into the server, which shows it in the console under
**Help** and in the help drawer of every page. These rules keep it uniform. They apply to chapters, page help, the
glossary and the tour.

## Files

| File | What it holds |
|---|---|
| `docs/manual/index.md` | The start page of the manual. |
| `docs/manual/<slug>.md` | A chapter. The slug is the file name and the address: `/help/<slug>`. |
| `docs/manual/glossary.md` | One `## Term` per entry. Its first paragraph is the tooltip; the rest is detail. |
| `docs/manual/pages/<key>.md` | The help of one console page, shown in the help drawer. |
| `docs/manual/tour.md` | The guided tour: one `## Step` per stop, in order. |

A translation goes into `docs/manual/<language>/` with the same file names (for example `docs/manual/de/backup-jobs.md`);
what is missing there falls back to English. See [German](#german) for the rules of the German manual.

## Front matter and title

Chapters and page help start with front matter; values are plain text, lists are written `[a, b]`. Then comes the title
as the only `#` heading at the top (it is also the title on GitHub).

Chapter:

```
---
audience: [operator, administrator]
group: back-up
order: 20
---
# Back up virtual machines
```

- `audience`: `everyone`, `administrator`, `operator`, `restore-operator`, `sql-publisher` (one or more).
- `group`: `start`, `back-up`, `restore`, `sql-publishing`, `administration`, `reference`.
- `order`: the place in its group.

Page help:

```
---
routes: [/jobs]
manual: backup-jobs#create-a-backup-job
---
# Backup Jobs

What is backed up, where to and when.

## Everyone
- …

## Operator
- …
```

- `routes`: the page's `@page` templates, written exactly as in the Razor file.
- `manual`: the chapter section that "Read more" opens.
- The text before the first heading is the intro. Then one section per audience, each a bullet list: `Everyone`,
  `Restore operator`, `Operator`, `Administrator`, `SQL publisher`. The drawer shows Everyone and the sections of the
  roles the reader has (a role includes the ones below it).

## Writing

- **For the reader's task.** Start a chapter with who it is for and what they need ("You need the Operator role and a
  repository."), then the steps. Explain how something works only as far as the reader needs it to decide or to fix a
  problem.
- **Steps** are a numbered list, one action per step. Name the menu path and the controls in bold exactly as the console
  shows them: **Backup Infrastructure → Repositories**, **Add repository**.
- **Short sentences**, active voice, second person or imperative. One idea per sentence.
- **One name per thing**, the one the console uses. Terms a reader may not know are in the glossary; link to them on
  first use: `[CBT](glossary.md#cbt)`.
- **Links** between files are relative Markdown links with an anchor: `[copy jobs](copy-jobs.md#create-a-copy-job)`.
  They work on GitHub and in the console. Do not link into console pages; give the menu path instead.
- **No internals:** no API calls of the hypervisors, no class or file names of the source, no spec ids, no lab results,
  no "before this version". Configuration keys belong in the configuration reference chapter only.
- **Examples** use documentation addresses (`192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`) and documentation names
  (`example.com`, `*.example`, `backup01.example.com`). Never real names or addresses. A test checks this.
- **No raw HTML.** The server renders Markdown without it.
- **Pictures** are example screens in `docs/manual/images/`, linked as `![What it shows](images/home.png)` after the
  paragraph they illustrate. They are only for pages where finding your way is the hard part; the steps stay in text.
  Every picture comes from the demo instance with made-up data: add it to `scripts/screenshots/shoot.py` and run
  `scripts/screenshots.sh`. Only the Kubernetes pictures come from a kind cluster with demo workloads on a test
  installation (`scripts/screenshots/shoot-kubernetes.py`), cropped to that cluster's own data. Never take a picture
  that shows a real installation's own names or addresses. The alt text says what the picture shows. A test checks
  that every picture exists, has alt text and is used.
- **Notes and warnings** that a reader must not miss are GitHub alerts: a blockquote starting with `[!NOTE]`,
  `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]`.
- **The tour** (`tour.md`): each `## Heading` is a stop; its id (the heading in lower case, spaces as hyphens) is the
  `data-tour` value of the element it points at. The first and the last stop point at nothing and are shown in the
  middle. Its text is plain: no lists, no links. A test checks that every menu entry has a stop, in menu order.
- **The glossary:** keep the first paragraph of an entry to one or two sentences; it is the tooltip of the term.

## German

The manual is also in German (`docs/manual/de/`). Each user picks the language under **Your Account**; the console
itself stays English. Every change of an English file is made in its German file in the same commit; a test fails
until it is.

**Structure.** A German file is the English file translated, nothing added or left out:

- The same front matter, plus `translated-from: <state>`, where the state is the first 12 hex digits of the SHA-256 of
  the English file (LF line ends). The test `ManualTranslationTests` names the current state when it differs. `tour.md`
  gets front matter in German only for this key.
- Every heading of level 2 and below ends with its English id: `## Einen Backup-Job anlegen {#create-a-backup-job}`.
  The id is what the English heading gets on GitHub (lower case, spaces as hyphens, punctuation dropped). Links, the
  console's help links, glossary terms, tour stops and page-help audiences use these ids. The `#` title has none.
- Page help sections keep their audience ids: `## Alle {#everyone}`, `## Operator {#operator}`,
  `## Administrator {#administrator}`, `## Restore operator {#restore-operator}`, `## SQL publisher {#sql-publisher}`.
- The same links, in the same order, with the same targets and anchors; the same pictures with German alt text.
  Links to sites stay as they are.
- Code, commands, paths, configuration keys, values, file names and alert keywords (`[!NOTE]`, `[!WARNING]`) are not
  translated. Examples keep their documentation names and addresses.

**Language.**

- Address the reader as "Sie". Steps in the imperative with "Sie": "Wählen Sie **New job**."
- Console labels, menu paths and buttons stay English, in bold, exactly as the console shows them:
  **Backup Infrastructure → Repositories**, **Add repository**. The sentence around them is German.
- IT German, as administrators speak: the established English terms where they are common, German where it is natural.
  Use the table below; one term per thing throughout.
- Short sentences, as in English. No vendor names, as in English.

| English | German |
|---|---|
| backup (noun), back up | Backup (das), sichern |
| backup job, copy job, tape job | Backup-Job, Copy-Job, Tape-Job |
| restore (noun), restore (verb) | Restore (der), wiederherstellen |
| restore point | Restore-Point (Plural Restore-Points) |
| file-level restore | Datei-Restore |
| instant recovery | Instant Recovery |
| repository, scale-out repository, extent | Repository (das; Plural Repositories), Scale-out-Repository, Extent |
| snapshot, shadow copy | Snapshot, Schattenkopie |
| chain, full, incremental, active full | Kette, Vollbackup, inkrementell, Active Full |
| retention | Aufbewahrung |
| change tracking (CBT) | Änderungsverfolgung (CBT) |
| application-consistent, crash-consistent | anwendungskonsistent, absturzkonsistent |
| guest agent, guest processing | Gast-Agent, Gastverarbeitung |
| credentials, key ring | Zugangsdaten, Schlüsselbund |
| object group | Objektgruppe |
| schedule, catch-up | Zeitplan, Nachholsicherung |
| proxy, session, pool, host, datastore, namespace, cluster, tape | unchanged: Proxy, Session, Pool, Host, Datastore, Namespace, Cluster, Tape |
| deduplication, encryption, throughput | Deduplizierung, Verschlüsselung, Durchsatz |
| publish (a SQL Server database) | bereitstellen; the glossary entry is "Bereitstellen (Publish)" |
| cleanup (of a repository's unused data), evacuate (an extent) | Aufräumen (Aufräumlauf), räumen |
| add (a repository, proxy, pool, …), create (a job) | hinzufügen, as the console's **Add**; anlegen. The search matches words as written, so one verb per action |
| manual, page help, tour, glossary | Handbuch, Seitenhilfe, Tour, Glossar |
| roles: Administrator, Operator, Restore operator, SQL publisher | unchanged, as the console names them |
