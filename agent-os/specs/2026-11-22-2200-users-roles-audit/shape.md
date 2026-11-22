# Users, Roles and Audit — Shaping Notes

## Scope

- More than one kind of user: four fixed roles, checked on every endpoint, for console users and API tokens alike.
- Users from three sources: local accounts (kept, also as break-glass), Active Directory (sign-in over LDAPS, role by AD group), and OIDC (Entra ID, Keycloak; role by group or app-role claim).
- An audit log of who did what: in the catalog, searchable in the console, and as structured log lines for Loki.
- Console: *Users & Roles* and *Audit Log* in the *Administration* group; actions disabled or hidden by role.

## Why

Every account that signs in is an administrator today (one role, one policy for all endpoints). Several people work with the server: some only restore, some run jobs, some only look. Changes and restores must be traceable, and sign-in should use the company directory instead of one more password per person.

## Decisions by the user (2026-11-22)

| Topic | Decision |
|---|---|
| Sign-in sources | Local users **and** Active Directory **and** OIDC. AD first, OIDC after. |
| Roles | Fixed roles, global: Administrator, Operator (runs jobs and restores), Restore operator (restores only), Read-only. They apply to API tokens too (a token acts with its user's roles). No object scoping, no custom roles. |
| Audit log | In the catalog, searchable in the console, and also as structured log lines that reach Loki. |
| Navigation | The *Administration* group (commit `13850c9`) holds *Users & Roles* and *Audit Log*. |
| Roadmap | "Users, roles and audit" (phase 2), started in parallel with computer backup phase 2. |

## Out of scope (this spec)

- Rights on single objects (a role for some VMs or jobs only) and custom roles.
- Token scopes beyond `full` and `metrics`.
- User provisioning from the directory (SCIM), back-channel logout, Microsoft Graph lookups for Entra ID group overage.
- MFA in the server itself (it comes from the identity provider).
- Syslog or SIEM forwarding of the audit log (Loki only).
- Separate database permissions for the audit table.

## Context

- **Visuals:** none.
- **References:** `references.md`; Identity, API tokens, the agent's LDAP code and the certificate pin pattern are reused.
- **Product alignment:** roadmap phase 2, "Users, roles and audit (user request 2026-11-06)"; API tokens (2026-11-06) were the first step and already act as their user.

## Standards applied

See `standards.md`: the conventions of the earlier specs, plus deny by default, no secret in any audit record or log line, TLS never disabled (pinning allowed), open-source libraries only.

## Answered after the draft (2026-11-22)

- **Who reads the audit log:** Administrators only.
- **AD lookup account:** yes, a read-only account re-checks directory users' groups every 15 minutes (directory users can then have API tokens).
- **OIDC first:** Entra ID, with app roles of the app registration as the role claim (Keycloak and groups later).

## Defaults until said otherwise

- **Restore operator and downloads:** may download files, database backups and SQL exports from restore points (every download is audited). Asked, not answered yet: confirm before phase A ships.
- **Audit retention:** 365 days.
- **Restore operator:** may migrate an instant recovery and stop restore sessions.
- **Operator:** may pause and resume jobs and change tape media states.
- **Break-glass:** `backdafuckup reset-admin` on the server host.
- **Existing users:** all stay Administrators at the migration.

## Still open

1. **AD groups:** their names (suggested `bdfu-Administrators`, `bdfu-Operators`, `bdfu-RestoreOperators`, `bdfu-ReadOnly`; configurable) and which domain controllers to use.
2. **Loki:** how the server's logs get there (a collector such as Grafana Alloy reading the JSON file on the Windows host, or a direct push) and which labels the team uses.
