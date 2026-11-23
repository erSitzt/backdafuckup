# References for scoped roles and the SQL publisher

- **Roles and policies:** `src/Backdafuckup.Server/Security/AppRoles.cs` (`Policies`, `AppRoles`), `EndpointRoles.cs` (the
  minimum role per endpoint), `RoleEndpointDataSource.cs` (policies added after mapping, 403 text), `UserRoles` in Contracts.
- **Users:** `Security/UserEndpoints.cs` (role per user, last-admin guard), `OidcSignIn.cs` (role from a claim).
- **Audit:** `Security/AuditLog.cs` (every change is recorded; assignments and groups will be too).
- **SQL:** `Api/SqlEndpoints.cs` (`StartPublishAsync`, exports, downloads, `/api/sql/databases`), `Sql/SqlPublishSessionRunner.cs`
  (target instance through the agent, free name), `SessionKind.SqlPublish` (unpublish = stop of that session).
- **Inventory for rules:** `Xen/XenInventory.cs` (VM `tags`, pool), vSphere inventory (folders; tags through the vSphere
  Automation API, public), `Computers` (`ComputerEntity`, agent host names).
