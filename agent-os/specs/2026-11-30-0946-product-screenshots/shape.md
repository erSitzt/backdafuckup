# Product Screenshots — Shaping Notes

## Scope

The README and the manual have no screenshots. Add:

1. a gallery in the README that shows what the product does and sells it;
2. example screens in the manual chapters where a picture helps the reader find their way. They show in the console's
   Help as well as on GitHub.

## Request (user, 2026-11-30)

"readme has no screenshots at all, we should ad example screens where it matters and we should update the github repo
readme with a collections of screenshots that sell the product"

## Decisions taken while shaping (defaults, to be revised on request)

- **Fictional data only.** No screenshot comes from the test server or any real environment. Committed files must not
  carry internal names, addresses or environment details, and masking real pages is fragile, so a picture is safe only
  if it is safe by construction.
- **A demo instance.** `tests/Backdafuckup.Demo` runs the real server and console against the test fakes (XCP-ng pool,
  vCenter, Kubernetes, tape library, storage array) on a real port. It sets up a fictional company through the API, the
  way an administrator would, and writes a fictional 14-day history (sessions, restore points, space samples) into the
  catalog. Names follow the manual's rules: `example.com`, `.example`, documentation addresses.
  - It is also useful on its own: a console full of plausible data to look at a page without a lab.
  - It builds with the solution, so it breaks visibly when the catalog or the API changes; it is not a test project.
- **Reproducible.** `scripts/screenshots.sh` starts the demo, runs Playwright (Python, in the Playwright Docker image, as
  for the other console checks), signs in and takes every picture listed in `scripts/screenshots/shots.py`. When the
  console changes, one command makes all pictures again.
- **One folder.** Pictures live in `docs/manual/images/`; the manual links them relatively (`images/x.png`, which works
  on GitHub) and the README links the same files. The server builds them in like the Markdown and serves them under
  `/api/help/images/{name}` to signed-in users; the manual's renderer rewrites the links.
- **Format.** PNG, 1440×900 CSS pixels; the README gallery and the manual use the same files. The repository and the
  server binary grow by the pictures' size, so the set stays small (about 15–20 pictures).
- **Where pictures go in the manual.** Only where finding one's way is the hard part: the console at a glance
  (Home), the job editor, the restore wizard, a session with its data path, the repositories, the SQL Server page,
  tape, the help drawer. Not on every chapter: they age.
- **README.** Rewritten from "first milestone" to what the product is today: one paragraph, the gallery, the feature
  list by area, requirements, a quick start, documentation links. Status line stays honest (not production-ready).
- The console has one light theme; pictures are in it.

## Context

- **Visuals:** none provided.
- **References:** the integration harness `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.cs` (fakes wired into
  `WebApplicationFactory<Program>`); `WebApplicationFactory.UseKestrel` (ASP.NET Core 10) for a real port; the
  Playwright scripts of the in-app help review (scratchpad, not committed).
- **Product alignment:** the mission's "easy-to-use UI on par with Veeam" is the main argument; the gallery leads with
  the console.

## Standards applied

- docs/manual-style — placeholders (documentation addresses, `example.com`), UI names in bold, pictures as part of the
  manual.
- console/help-and-hints — the help drawer and manual render pictures; no change to hints.
- Repository rule (memory): no internal names, IPs, work email, environment details or references to internal documentation in commits.
