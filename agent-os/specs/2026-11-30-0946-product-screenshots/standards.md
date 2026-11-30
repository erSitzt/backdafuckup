# Standards for Product Screenshots

## docs/manual-style (`docs/manual-style.md`)

- Examples only with documentation addresses (RFC 5737, RFC 3849) and documentation names (`example.com`, `.example`).
  The demo's names and addresses follow the same rule, so its pictures can be committed.
- UI names in bold as the console shows them; a picture does not replace the steps in text.

## console/help-and-hints (`agent-os/standards/console/help-and-hints.md`)

- The manual is the one place for longer explanations; pictures are part of the manual and show in the help drawer and
  under Help.

## Security

- `/api/help/images/{name}` needs a signed-in user, like the rest of `/api/help`; only names of embedded pictures are
  served (no paths).
- Markdown stays without raw HTML; pictures are Markdown images.

## Repository rules

- No internal names, IPs, work email, environment details or references to internal documentation in committed files. Pictures come only
  from the demo instance.
