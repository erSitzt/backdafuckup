# Repository detail page — Shaping Notes

## Scope

There is a page per repository, of every kind. It shows what the repository holds:
- an overview: space, restore points, ≈ stored, data reduction, last maintenance, and the repository's settings;
- the content per backup job, per copy job and "Without job". Each group lists its objects with restore points, SQL
  Server backups, ≈ stored size, share of the repository, and oldest and newest point. Rows lead to the Backups page,
  filtered.

From that page an administrator can delete whole backups in this repository: all points of a job, of an object, or all
points without a job. One session does it, with a preview first and one garbage collection at the end.

## Decisions

- **Why (2026-12-15):** the user asked whether repositories can be browsed, and how a comparable product shows its
  content. That product shows a Backups node per job, with repository, points and size. Its properties list the files
  and the points per VM. Orphaned and imported backups have their own nodes. "Delete from disk" removes a whole backup.
- **Already done before this spec:** 96ac801 links the repository list's restore point count to
  `/backups?repo=<id>`. The Backups page already groups by job, copy job and "Without job". The new page does not copy
  that list. It summarises per job and object and links there.
- **User choices:**
  - The page has an overview plus content per job (not the whole Backups list embedded, and not only a better
    Backups page).
  - Deleting whole backups belongs in this spec.
  - No visuals: the layout follows the scale-out page and the Backups groups.
- **Scale-out:**
  - The same page route serves it, with a new **Contents** tab next to Extents, Chains and Settings.
  - An extent's id leads to its scale-out repository.
- **Deleting:**
  - It needs the Administrator role, like deleting one restore point.
  - The runs ride on the repository maintenance session (`MaintenanceRequest.DeletePoints`), one per repository or
    extent. They delete first, then collect garbage once.
  - The points are marked Deleting at the start, so they leave the lists at once. Maintenance still waits until no
    backup runs.
  - It skips immutable points (S3 Object Lock), points an instant recovery runs from, and pinned points, each with its
    reason.
  - SQL Server backups follow their own retention: the page counts them but does not delete them.
  - Changed by the user on 2026-12-15 after the live check: SQL Server backups that no job keeps any more (those
    without a job, and those of a removed copy job) are deleted with them; nothing else would ever remove them. A
    job's own still follow its SQL retention, and the preview says so.
  - Decided by the user on 2026-12-17: the marks belong to the session through its list of ids. A stopped or
    failed session makes what it did not get to available again (also when stopped while waiting); when the service
    stops they stay marked and its next start deletes them. No owner column on the rows.
- **No raw file browser** of the repository folder. Its chunks and pack files (opaque names when encrypted) explain
  nothing; the logical view replaces it.
- **No vendor names** in committed texts.

## Context

- **Visuals:** none.
- **References:** see references.md (`ScaleOut.razor`, `Backups.razor`, `Repositories.razor`, `ScaleOutChains`,
  `BackupVms`, the single restore point DELETE, `MaintenanceSessionRunner`, `SessionQueue`).
- **Product alignment:** this belongs with the repository work (pack files, scale-out, S3). It makes the cleanup of
  old backups an operation in the console instead of a script.

## Standards Applied

- **console/help-and-hints:**
  - hints, terms and empty states on the new page and the delete panel;
  - disabled actions name the role they need.
- **docs/manual-style:** the new manual sections in `repositories.md` and `scale-out.md`, and the German mirror.
