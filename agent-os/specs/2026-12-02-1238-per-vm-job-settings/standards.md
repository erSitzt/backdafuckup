# Standards for Settings per VM in Backup Jobs

The following standards apply to this work.

---

## console/help-and-hints


Every explanation in the console has one place, chosen by what it explains. The prose of the manual, the page help, the
glossary and the tour lives in Markdown under `docs/manual/` (see `docs/manual-style.md`); the console only points to it.

## Where an explanation goes

| What | How |
|---|---|
| A form field that is not self-explanatory | One `HelperText` sentence under the field. |
| A switch or checkbox that needs a word more | `<FieldNote>` right below it (they have no HelperText); the label stays short. |
| The unit of a field | In the label, in parentheses: "Upload limit (Mbit/s)". Nothing else goes in parentheses. |
| Empty or zero means something | In the HelperText, written "Empty: …" and "0: …" ("0: no limit"). Never "0 =" and never "e.g." in a label. |
| A note about a whole step, dialog or section | `<Hint>` (an Info alert), optionally with a `ManualLink`. |
| A risk or something that cannot be undone | A Warning alert (Error for data loss), saying what happens. |
| A term a user may not know (CBT, NBD, extent, …) | `<Term Key="…">` on its first use on the page; the key is a heading of `docs/manual/glossary.md`. |
| More than a sentence or two | A `ManualLink` to the chapter section instead of more text in the page. |
| An icon button | `MudTooltip` with the action as text, and the same text as `aria-label`. |
| An action the user's role does not allow | `RoleGate` (it greys out and says which role is needed), as before. |
| An empty list | `<EmptyState>`: what would be here, what to do (a button only if the role may do it), a `ManualLink`. |
| What a page is for | `docs/manual/pages/<key>.md`, shown in the help drawer. Not a long `PageHeader` description: one sentence there. |

## Wording

- Sentence case for every label, button, hint and message; Title Case only for menu entries and page titles.
- A page title is the same words as its menu entry.
- Name the thing as the console names it elsewhere (one name per thing; check the glossary).
- Short, plain sentences in the second person or imperative. No internal names, no implementation details.
- The password rule reads the same everywhere: "At least 12 characters."

## Tests

- `ManualLink` keys, `Term` keys and the `manual:` entries of page help must resolve to a chapter, anchor or glossary
  heading (a content test scans the Razor files).
- Every routable page has page help.
- Labels carry no "e.g.", "0 =", "0:", "empty:" or "(optional"; no `help-text` captions and no hand-made helper texts
  (`ManualContentTests`).

---

## docs/manual-style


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
what is missing there falls back to English.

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

---

## Additions for this spec

- **Fail loudly, with context:** a VM whose settings cannot be applied (credential gone, disk not found, no disk left)
  says so in the session log with the VM, the job, the disk (name, slot, size) and what was done instead.
- **Say what differs:** the session log names each VM's deviations from the job, so a run can be understood without
  opening the job.
- **Nothing silently lost:** a disk the exclusion no longer finds is backed up, with a warning; databases whose files
  are not in the restore point are named and kept out of the SQL catalog.
- **Public sources only:** the Veeam user guide is used as a feature list. Nothing from purchased products, their
  binaries or their code.
- **Placeholders** in docs, specs and tests (`backup01.corp.example`, `10.26.x.y`, …), never internal names or
  addresses.
- **Tests** run with `nice -n 19 ionice -c 3`.
