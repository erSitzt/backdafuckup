# References for restoring DNS zones and records

## Similar Implementations

### AD explorer: tree, search, object, compare

- **Location:**
  - `src/Backdafuckup.Agent.Core/AdQueries.cs`, `AdCompare.cs`, `AdJobs.cs` (`AdJobRunner.Run`);
  - `src/Backdafuckup.Agent.Protocol/AdProtocol.cs`.
- **Relevance:** the DNS reader is a new set of job kinds next to tree and search.
- **Key patterns:**
  - backup and live connections per job, the object states, paging with a cookie, Show-Deleted lookups by objectGUID;
  - every query is rooted at the domain NC today, so DNS needs a root per naming context.

### Object restore

- **Location:** `src/Backdafuckup.Agent.Core/AdRestorer.cs`.
- **Relevance:** zones and names in Deleted Objects are brought back the same way.
- **Key patterns:**
  - reanimation (Modify with Show-Deleted: delete `isDeleted`, replace `distinguishedName`);
  - parents first;
  - steps and outcomes per item;
  - the plan written without writing anything.

### Group policy restore

- **Location:** `src/Backdafuckup.Agent.Core/AdGpoRestorer.cs`, `AdExplores.StageGposAsync`, and the "Group
  policies" tab in `AdExplorer.razor`.
- **Relevance:** the pattern for a special kind of AD data with its own restore logic, inside the same plan and restore
  job, with its own tab and its own choices in `AdRestoreRequestDto`.

### Server and API

- **Location:**
  - `src/Backdafuckup.Server/Ad/AdExplores.cs` (agent jobs, restore session, capability check);
  - `src/Backdafuckup.Server/Api/AdEndpoints.cs`;
  - `src/Backdafuckup.Contracts/Ad.cs`;
  - `src/Backdafuckup.Server/Security/EndpointRoles.cs`.
- **Key patterns:** one endpoint per agent job, roles per endpoint, the confirmation by typing the live domain, and
  the session log.

### Test fakes

- **Location:**
  - `tests/Backdafuckup.Agent.Tests/InMemoryAd.cs` (`InMemoryDirectory`, `FakeAdEnvironment`);
  - `AdRestoreTests.cs`, `AdGpoTests.cs`;
  - `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.Ad.cs` with `FakeGuestAgent`.
- **Key patterns:** a filter subset and Show-Deleted in memory. The rootDSE knows only the domain, configuration and
  schema NCs, so it needs application partitions and a Deleted Objects container per NC.

## Specifications

- [MS-DNSP] 2.3.2.1 `dnsProperty`, 2.3.2.2 `dnsRecord`, 2.2.2.1.1 `DNS_RECORD_TYPE`, 2.2.2.2.4.23
  `DNS_RPC_RECORD_TS` (the tombstone record): Microsoft's public open specifications.
