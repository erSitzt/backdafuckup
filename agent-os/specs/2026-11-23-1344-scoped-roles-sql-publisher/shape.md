# Scoped roles and the SQL publisher — Shaping Notes

## Scope

Developers publish SQL Server databases from restore points themselves, as new databases on test instances, without being
able to change or overwrite anything on production servers. That needs permissions on objects, not only the four global
roles of spec 2026-11-22-2200: a role that holds only for a group of servers, VMs or SQL instances.

## Decisions (user, 2026-11-23)

- **SQL publisher** may: publish a database of any restore point as a *new* database (publish never overwrites: a taken
  name gets a suffix); unpublish the databases they published themselves (not others'); export databases as .bak files
  and download them; see everything a Read-only user sees (jobs, sessions, all restore points).
- **Targets:** only SQL instances (their VMs or computers) in groups an administrator allows. Production servers are never
  a target unless someone puts them into such a group.
- **Groups are defined in backdafuckup:** named object groups with members chosen by hand or by rules (XCP-ng tag, vSphere
  tag or folder, name pattern, connection, computer), the same for VMs, computers and SQL instances.
- **Model for all roles, SQL first:** a role assignment is "role on scope" (global or a group) for every role; the first
  phase builds the SQL publisher, scoped versions of the other roles follow.

## Context

- **Visuals:** none.
- **References:** spec 2026-11-22-2200 (roles, users, audit; phases A, B, C, E built), `Security/EndpointRoles.cs`,
  `Security/RoleEndpointDataSource.cs`, `Api/SqlEndpoints.cs` (`/api/sql/publishes`, exports, downloads),
  `Sql/SqlPublishSessionRunner.cs` (free database name, never overwrite), inventory (`XenInventory`, vSphere inventory:
  tags, folders), computers (`ComputerEntity`).
- **Product alignment:** roadmap item *Users, roles and audit*; developers using backups for test data.

## Standards applied

- Public APIs only, no code from purchased products; English docs; placeholders instead of internal names (spec
  2026-11-01-2134 standards).
