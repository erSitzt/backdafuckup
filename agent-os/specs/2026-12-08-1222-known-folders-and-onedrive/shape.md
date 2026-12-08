# Known folders and OneDrive in folder backups — Shaping Notes

## Scope

Folder jobs of computers get the known folders of every user profile (Desktop, Documents, Pictures, Downloads, Music,
Videos, Favorites) as checkboxes, found wherever they are redirected, OneDrive included. Files OneDrive keeps only
online are left out and counted. Numbers in the server's texts follow its regional settings.

## Decisions

- **Checkboxes per profile** (user, 2026-12-08), not placeholders and not only the logged-on user.
- **Online-only files: skip and count** (user, 2026-12-08); never download.
- **Number format: the server's regional settings** (user, 2026-12-08), also inside log lines; not per user.
- **Hives of profiles not logged on are read from a copy** (`RegLoadAppKey`), so a logon at that moment is not disturbed.
- **Shares are not followed:** a known folder on a share is left out with a warning; that data is on the file server.

## Context

- **Prompted by:** the first folder job of a workstation into a repository on a proxy (runbook P24): `…\Desktop` did
  not exist, because it is in OneDrive.
- **Visuals:** none.
- **References:** see `references.md`.
- **Product alignment:** computer backup (roadmap), folder backups of spec 2026-11-22-1608, change detection of spec
  2026-12-04-1144.

## Standards Applied

- console/help-and-hints — the new checkboxes and their help text.
- docs/manual-style — manual changes in both languages.
- Project rules — no vendor or internal names in committed texts, tests through `scripts/test.sh`.
