# Change detection in folder backups — Shaping Notes

## Scope

Folder backups of computers take unchanged files over from the previous restore point. Today "unchanged" means the same
size, modification time, change time and file id. Windows writes registry hives and their logs without changing any of
these, so an incremental folder backup keeps old hive content. This spec makes folder backups find every change that
their snapshot holds, using the file system's own records, an always-read list and a periodic full read, and shows where
it has to fall back. Disk images are not changed: they already read every used block and compare by hash.

## Decisions

- **Best and safest variant without a driver** (user, 2026-12-04, after comparing with the requirements catalogue the user keeps):
  - an MFT record stamp from the snapshot;
  - an always-read list (loaded hives plus job masks);
  - a periodic full read;
  - visible fallbacks.
- **Defaults confirmed** (user, 2026-12-04): full read every 7 days; always-read masks `*.ost`, `*.pst`, `*.sqlite`, `*.db`.
- **No archive bit:**
  - clearing it writes to the source;
  - other tools share and clear it;
  - the stamp makes it unnecessary.
- **No kernel driver**, for the reasons in the plan.
- **Stamp from the snapshot, not the live volume:** a stamp read after the snapshot could be newer than the content saved, and the next run would then miss a change.
- **Listings without stamps stay `BDTL` v1 byte for byte**, so other kinds of file trees keep their listings and deduplication.
- **Measured before shaping** (2026-12-04):
  - Change journal numbers of loaded hives move within minutes while all timestamps stand still.
  - `fsutil usn readdata` cannot open loaded hives (sharing violation), while a handle with `FILE_READ_ATTRIBUTES` only can.
  - Hive `regf` sequence numbers rise between every two backups.

## Context

- **Visuals:** none.
- **References:** see `references.md`.
- **Product alignment:**
  - computer backup (phase 2 of the roadmap);
  - the requirements catalogue for client backups (A1 to A11, P1 to P7), kept by the user outside the repository.

## Standards Applied

- console/help-and-hints — the two new job settings and their help.
- docs/manual-style — the manual section "How changes are found".
- Project rules — loud errors with context, placeholders only, public sources only, tests through `scripts/test.sh`.
