# Standards for the In-App Manual and Context Help

These conventions from earlier specs still apply:
- **Foundation** (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`):
  - .NET 10, nullable references, warnings as errors;
  - async I/O with the cancellation token last;
  - REST under `/api`, with ProblemDetails;
  - xUnit, with the categories Unit, Integration (Docker, Testcontainers) and Lab.
- **Users, roles and audit** (`../2026-11-22-2200-users-roles-audit/standards.md`):
  - deny by default;
  - every endpoint states its role in `Security/EndpointRoles.cs`.
- **Roles on object groups** (`../2026-11-23-1344-scoped-roles-sql-publisher/standards.md`): a user with roles on groups only sees the pages of their groups.

Docs and code are in English. Committed files contain no internal names, addresses or descriptions of our environment.

## New standards

- `agent-os/standards/console/help-and-hints.md`: where each kind of explanation goes in the console.
- `docs/manual-style.md`: how the manual, page help, glossary and tour are written.

## Additions for this spec

### One source for prose
- All end-user prose lives in `docs/manual/`: chapters, page help, glossary and tour.
- The console holds no long explanation of its own. It points into the manual with `ManualLink`, `Term` and the help drawer.
- A translation is a copy of the folder. That way, German can come later without touching Razor files.

### Safe rendering
- Markdown is rendered on the server with Markdig. Raw HTML is off.
- Links are rewritten only from relative `.md` links to `/help/...`. All other links stay as written, and external ones open in a new tab.
- The console shows only HTML that the server rendered from the embedded files. Nothing a user types is ever rendered as HTML.

### Access
- `/api/help/*` needs a signed-in user. That includes users with roles on object groups only, and SQL publishers.
- Getting-started changes need the Administrator role.
- The manual does not name objects of the installation. Page help shows tips by role, not data.

### Placeholders
- Examples in the manual use documentation addresses (RFC 5737) and documentation names (RFC 2606 / 6761: `example.com`, `.example`).
- A content test enforces this with generic rules. It never names real hosts or networks.

### Checked by tests, not by review
- Links and anchors resolve.
- Every page has help.
- Every key used in Razor exists.
- Tour steps follow the menu.
- Labels follow the hint rules.
