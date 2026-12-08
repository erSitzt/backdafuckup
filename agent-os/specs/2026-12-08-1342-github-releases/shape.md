# GitHub releases with a Windows setup — Shaping Notes

## Scope

backdafuckup gets GitHub releases like its sibling project inventory: on a tag, a workflow builds a signed Windows
setup, the server as a ZIP, tape-recover and checksums, and publishes them. The server shows in the console when a newer
release exists.

## Decisions

- **Setup + ZIP like inventory** (user, 2026-12-08), not only a ZIP.
- **Tags on main** (user, 2026-12-08); `main` was fast-forwarded to `feat/vsphere` the same day.
- **Update check shows only** (user, 2026-12-08): no self-update, since a restart has to wait for running sessions.
- **The setup installs PostgreSQL 17** when none is there (user, 2026-12-08), as `scripts/deploy` does, from the EDB
  binaries with a pinned hash; an offline ZIP can be given.
- **Same signing certificate as inventory** (user, 2026-12-08); the user adds the secrets, the `.cer` is checked in.
- **The tag must equal `VersionPrefix`**, so the repository says what was released and runbook rows stay true.
- **An update refuses while sessions run** (as `bdfu_deploy.py install`), through a new `backdafuckup.exe --busy`, and
  keeps the previous version to restore when the new one does not become healthy.
- **Ask before the first tag:** a tag publishes.

## Context

- **Prompted by:** the user, "we dont have any releases like inventory" (2026-12-08), together with the missing Buy Me
  a Coffee link (fixed the same day in `.github/FUNDING.yml`).
- **Visuals:** none.
- **References:** see `references.md`.
- **Product alignment:** the README's status note (in development, a reference installation); a release makes the
  installation repeatable without the source code.

## Standards Applied

- console/help-and-hints — the update chip, the About section and the Updates tab.
- docs/manual-style — installation and settings chapters in both languages.
- Project rules — placeholders only, secrets never committed or logged, nothing deleted that the product did not make.
