# References for the repository detail page

## Similar Implementations

### Scale-out repository page

- **Location:** `src/Backdafuckup.Web/Pages/ScaleOut.razor`
- **Relevance:** the only repository detail page today: a header with actions, tabs, tables, the Rebalance inline
  panel (preview, then start).
- **Key patterns:** the PageHeader with a back button; `MudTabs`; `CapacityBar`; the inline panel for a preview with
  a confirm button.

### Backups page groups

- **Location:** `src/Backdafuckup.Web/Pages/Backups.razor` (`BuildGroups()`), `src/Backdafuckup.Server/Api/BackupVms.cs`
- **Relevance:** it groups by backup job, copy job (existing or removed) and "Without job". It also has the query
  parameters `repo`, `job` (repeatable; `00000000-…` = without job) and `q`.
- **Key patterns:** the same grouping on the server; `ScaleOut.RepositoryGroups.LogicalAsync` maps extents to their
  scale-out repository.

### Chains of a scale-out repository

- **Location:** `src/Backdafuckup.Server/ScaleOut/ScaleOutChains.cs`
- **Relevance:** it aggregates restore points and SQL Server backups per job, object and extent in SQL (count,
  `NewStoredBytes`, newest, name).
- **Key patterns:** `GroupBy` on `JobId`, `VmNativeId` and `RepositoryId`, with SQL backups merged.

### Repository list

- **Location:** `src/Backdafuckup.Web/Pages/Repositories.razor`
- **Relevance:** the tables per kind and the `Actions` row menu (GC, import, convert, remove). It has `Points`/`BackupsOf`
  (96ac801).
- **Key patterns:** links to the detail page; `RoleGate`; `Auth.Needs` on disabled items.

### Deleting one restore point

- **Location:** `src/Backdafuckup.Server/Api/OperationEndpoints.cs` (`points.MapDelete`), `src/Backdafuckup.Server/Engine/CatalogDeletes.cs`
- **Relevance:** the checks (instant recovery use, immutable until), the mark with compare-and-set, deletion from the
  repository, change token release, catalog removal, then maintenance.
- **Key patterns:** to be moved into a shared `RestorePointDeletion` that the endpoint and the maintenance run both
  use.

### Maintenance session

- **Location:** `src/Backdafuckup.Server/Engine/RestoreSessionRunner.cs` (`MaintenanceRequest`, `MaintenanceSessionRunner`),
  `src/Backdafuckup.Server/Engine/SessionQueue.cs` (`EnqueueMaintenanceAsync`), `src/Backdafuckup.Server/Engine/EngineServices.cs`
- **Relevance:** one per repository at a time and not during backups. A queued session takes a new request; it will
  merge the delete lists.

### Roles

- **Location:** `src/Backdafuckup.Server/Security/EndpointRoles.cs`
- **Relevance:** the role per endpoint. Deleting a restore point needs Administer; `/chains` is ReadOnly.
