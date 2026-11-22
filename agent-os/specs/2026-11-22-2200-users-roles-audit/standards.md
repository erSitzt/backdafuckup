# Standards for Users, Roles and Audit

The conventions of the foundation spec apply (`../2026-11-01-2134-xcpng-backup-foundation/standards.md`), and those of the later specs:
- only public, documented interfaces and open-source libraries (MIT, Apache-2.0); nothing taken from a purchased product;
- errors and log lines name the place (user, endpoint, domain controller, identity provider);
- docs and code in English; no internal names, addresses or descriptions of our environment in committed files (`corp.example`, placeholders).

## Additions for this spec

### Deny by default
- The fallback policy is the highest role. Every endpoint states the role it needs; a test fails for any endpoint that does not.
- A 403 says which role was missing, never more (no data of the object).
- Machine endpoints (agents, proxies, movers, cluster and tape agents) keep their own keys and never accept a user cookie or token as a substitute.

### Secrets stay secret
- Passwords, tokens, client secrets and credential values never appear in the audit log, the server log or an error text; credential changes are recorded by name only.
- Directory passwords are used for one bind and not stored. OIDC client secrets and lookup-account passwords are stored with the credential protector like other credentials.

### TLS is never turned off
- LDAP only over LDAPS or StartTLS; OIDC only over HTTPS.
- A certificate the host's trust store does not know is accepted only by its pinned SPKI SHA-256, shown to the administrator at the test and stored; a check that returns true without comparing anything is not allowed.

### One role per user, one source of truth
- A user has exactly one role. For directory and OIDC users it is derived at sign-in (and at the re-check) from the mapped groups or claims; the highest mapped role wins.
- At least one local Administrator always exists.

### The audit log is append-only for the application
- No endpoint changes or deletes an audit event; only the retention purge removes old ones.
- Every event has a user (or `system` / `cli`), an action, a target, a result and a time; the structured log line carries the same fields.
