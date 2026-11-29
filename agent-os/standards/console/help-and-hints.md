# Help and hints in the console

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
