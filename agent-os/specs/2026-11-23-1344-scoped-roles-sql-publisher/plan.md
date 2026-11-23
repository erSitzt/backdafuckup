# Scoped roles and the SQL publisher — Plan

## Context

Spec 2026-11-22-2200 gives every user one global role. Developers should publish SQL Server databases from restore points
onto test instances themselves, and nothing more on production servers. That needs roles that hold on a group of objects
only. Decisions: `shape.md`.

## 1. Model

- **Object groups** (`object_groups`: id, name, description): a set of VMs, computers and SQL instances, by
  - **members** chosen by hand (`object_group_members`: kind vm | computer | sql-instance, connection id, native id, for
    an instance also its name), and
  - **rules** (`object_group_rules`: kind and value), evaluated against the inventory: XCP-ng VM tag, vSphere tag or folder
    (with its subfolders), name pattern (`dev-sql-*`), every VM of a connection, every computer, a computer by name.
  An object is in a group if a member names it or a rule matches it. A SQL instance is in a group if it is a member, or its
  VM or computer is. Membership is computed from the inventory (cached, refreshed with it) and shown as a preview while a
  group is edited ("12 VMs, 3 instances").
- **Role assignments** replace the single role per user (`role_assignments`: principal, role, scope). The principal is a
  user, or later a directory group or an identity provider claim value. The scope is *global* or an object group. Today's
  role of a user becomes a global assignment (migration). A user can have one global role and any number of scoped ones.
- **Roles:** the four of spec 2026-11-22-2200 keep their meaning globally and can be scoped later. New: **SQL publisher**
  (`SqlPublisher`), which needs a scope for its targets.
- **Permissions** (code, not configured): each role is a set of permissions, e.g. `read`, `sql.publish`, `sql.unpublish.own`,
  `sql.export`, `sql.download`, `restore.vm`, `job.run`, `config.change`. A global role grants its permissions on every
  object; a scoped one on the objects of its group.

| Role | Permissions | Scope applies to |
|---|---|---|
| SQL publisher | `read` (everything Read-only sees, all restore points), `sql.publish` (as a new database), `sql.unpublish.own`, `sql.export`, `sql.download` | the publish **target** instance (must be in the group); sources are any restore point |
| Read-only … Administrator | as in spec 2026-11-22-2200 | later: the objects a restore, run or change touches |

## 2. Enforcement

- **Endpoints keep their minimum role** in `EndpointRoles`, now as a permission (`Permission.SqlPublish` etc.). An endpoint
  that acts on an object also states which object (route value or request field: the publish target's VM and instance);
  `IPermissionService.CanAsync(user, permission, object)` checks the user's assignments: global, or scoped with the object
  in the group.
- **SQL publisher, concretely:**
  - `POST /api/sql/publishes`: allowed with `sql.publish` on the target (`TargetVmNativeId` + `TargetInstance`); otherwise 403
    "Your role SQL publisher allows publishing to the instances of the groups dev-sql, qa-sql; SQL01\PROD is in none of them."
    Publishing never overwrites (a taken name gets a suffix: `SqlPublishSessionRunner`); a test keeps it so.
  - Unpublish (stop of a `SqlPublish` session): allowed for their own sessions (`TriggeredBy` = the user).
  - `POST /api/sql/exports`, export and backup-set downloads: `sql.export` / `sql.download`.
  - `POST /api/sql/restores` (overwrites): not allowed.
  - Target lists: `/api/sql/databases` and the publish dialog offer only instances in the user's groups (a new
    `GET /api/sql/publish-targets`).
- **Tokens** act with their user's assignments, as roles do today.
- **The console** asks the server what the user may do on an object (`permissions` in the DTOs of instances and restore
  points), so buttons follow scopes, not only the global role.

## 3. Directory and identity provider

- Group mapping (AD groups, OIDC claim values) maps to *assignments*: "group CN=bdfu-sql-publishers → SQL publisher on
  dev-sql". The highest global role still comes from the four role groups; scoped assignments add to it.

## 4. Console

- *Users & Roles* gets **Groups** (list, editor with members, rules and the live preview) and, per user, **Assignments**
  (global role plus scoped roles).
- SQL pages: the publish dialog lists only allowed targets; *My publishes* shows the user's published databases with
  *Unpublish*.
- The audit log records group and assignment changes (as every change) and each publish with source, target and new name.

## 5. Phases

1. **F1 — groups:** tables and migration, rule evaluation against the inventory, preview, `/api/object-groups*`
   (Administrator), console page. Tests: rule matching per platform (XCP-ng tag, vSphere tag and folder, pattern, computer),
   instance via its VM.
2. **F2 — assignments and permissions:** `role_assignments` (migration from the current role), `IPermissionService`,
   permissions per role, `EndpointRoles` as permissions; existing behaviour unchanged (all assignments global). Tests: the
   role matrix of spec 2026-11-22-2200 still passes.
3. **F3 — SQL publisher:** the role, target checks on publish, own-unpublish, export and downloads, `publish-targets`,
   console (assignments on Users & Roles, publish dialog, My publishes), docs. Tests: a publisher publishes onto an allowed
   instance, is refused for another (403 naming the groups), cannot restore, unpublishes own but not others' publishes,
   exports and downloads; a token of a publisher behaves the same.
4. **F4 — mapping:** AD groups and OIDC values to scoped assignments.
5. **F5 — scoped standard roles** (e.g. Restore operator on a team's VMs): restore points and lists filtered by scope,
   object checks on restores, runs and changes.

Each phase: tests green, admin guide (*Users, roles and audit*) and runbook updated, commit and deploy.

## As built (F1–F3, 2026-11-23)

- **Global role unchanged:** the four roles stay ASP.NET Identity roles (one per user). Scoped roles are a separate table
  `scoped_role_assignments` (user, role, group); `role_assignments` with principals and a migration of the global role
  waits for F4/F5, where directory groups become principals.
- **Permissions in code:** one more policy, `SqlPublish` = Restore operator and above, or a `SqlPublisher` assignment on any
  group (`ScopedRoleHandler`). The endpoints on it check the object: `SqlPublishScope` (publish, export, the SQL inventory,
  `GET /api/sql/publish-targets`), own sessions only for stop and export downloads; `SqlPublishSessionRunner` checks again
  at the start of a publish or export.
- **Groups** (`object_groups`, `object_group_members` with an optional instance, `object_group_rules`) resolve against the
  stored inventory (`inventory` table, the Infrastructure page's) plus the computers; preview and a miss rescan the
  connections (at most every two minutes). Rules built: name pattern, XCP-ng tag (now in the inventory as `tags`),
  vSphere folder with subfolders, every VM of a connection, every computer. vSphere tags need the tagging REST API: later.
- **Console:** *Users & Roles* has *Object groups* (editor with members, rules, preview) and per user *On groups*; the SQL
  database page gates restore/overwrite (Restore operator) and publish/export (also SQL publisher), offers only allowed
  VMs and instances, and has *Export .bak* (of the base restore point); *SQL Server databases* lists *My publishes*.
- **F4 (identity provider part):** `auth.oidc` holds `ScopedValues` (claim value → scoped role on a group). At each OIDC
  sign-in `OidcSignIn.SyncScopedAsync` sets the user's assignments with `source = oidc` to what the values give (manual
  ones untouched); a scoped value alone signs in without a global role. The users list marks provider roles; `PUT
  /api/users/{id}/scoped-roles` replaces only manual ones; a group referenced by a value is in use. Directory groups get
  the same with phase D.
- **SQL only (user's choice 2026-11-23):** a SQL publisher without a global role (`None`, or a provider value for the
  group only) reaches only the SQL area: policy `SqlRead` (Read-only, or a SqlPublisher assignment) on the SQL databases,
  `publish-targets`, `GET /api/agents` (filtered to the groups' VMs), the account lists, and the sessions (filtered to the
  ones they started; the live hub adds them to the dashboard group only with a global role and lets them join their own
  sessions only). The console shows a reduced menu and sends *Home* to the SQL databases.
- **Fixed on the way:** `POST /api/sql/inventory` was Operator, so a restore operator could not *Connect* in the restore
  dialog; it is Restore operator now.

## 6. Risks

| Risk | Meaning | Mitigation |
|---|---|---|
| A target check forgotten | A publisher reaches a production instance | Publish is the only endpoint with `sql.publish`; the check is in the endpoint and in the session runner (defence in depth); tests per path. |
| Rules match too much | A pattern catches a production server | The preview lists the members before saving; the audit log records each change. |
| Inventory lag | A newly tagged VM is not yet a member | Membership is re-read with the inventory; a publish re-checks at start. |
| Production data in exports | Publishers download .bak files | Chosen by the user; every export and download is audited. |

## 7. Tests

- Unit: rule matching; permission evaluation (global vs scoped, several assignments, instance via VM).
- Integration: the publisher flows of F3; the role matrix unchanged after F2; group and assignment changes audited.
- Console: groups editor with preview; publish dialog lists only allowed targets.
- Lab: a publisher user publishes from the lab SQL server's restore point onto a test instance in a group and is refused
  for an instance outside it.
