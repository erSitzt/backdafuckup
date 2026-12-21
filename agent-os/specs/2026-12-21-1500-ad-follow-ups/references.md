# References for the AD follow-ups

## Similar Implementations

### Group policy restore

- **Location:** `src/Backdafuckup.Agent.Core/AdGpoRestorer.cs`
- **Relevance:** WMI filters and site links extend it.
- **Key patterns:** `AddLinks` (gPLink segments by policy name, live container by objectGUID), the DACL step with
  `ReadSecurityDescriptor`/`WriteSecurityDescriptor`, `Step(...)` for plan and restore in one pass.

### DNS restore

- **Location:** `src/Backdafuckup.Agent.Core/AdDns.cs`, `AdDnsRestorer.cs`, `src/Backdafuckup.Web/Pages/AdExplorer.razor`
  (tab "DNS")
- **Relevance:** per-entry choice with default ticks (backup-only ticked, live-only unticked), a restore rooted at an
  NC other than the domain, a tab with its own lists and the shared plan dialog.
- **Key patterns:** keys for matching entries, the `Where`/`Changed` row model, `AdDnsRestoreDto` inside
  `AdRestoreRequestDto`.

### Object view and restore

- **Location:** `src/Backdafuckup.Agent.Core/AdQueries.cs` (`Object`, `Classify`), `AdCompare.cs` (states, the
  attribute view, `NotRestored`), `AdRestorer.cs` (reanimate, re-create, attributes)
- **Relevance:** permissions join the object view; the Sites tab reuses the object dialog with another NC root.

### Agent and server plumbing

- **Location:** `src/Backdafuckup.Agent.Core/AdJobs.cs` (job dispatch, mounts, `ReadLiveFacts`),
  `src/Backdafuckup.Agent/WindowsAdEnvironment.cs` (Binary list, SD read and write),
  `src/Backdafuckup.Agent.Protocol/AdProtocol.cs`, `AgentProtocol.cs` (capabilities),
  `src/Backdafuckup.Server/Ad/AdExplores.cs`, `Api/AdEndpoints.cs`, `Contracts/Ad.cs`

### Tests

- `tests/Backdafuckup.Agent.Tests/InMemoryAd.cs` (several NCs, Deleted Objects per NC), `AdGpoTests.cs`,
  `AdDnsTests.cs`, `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.AdDns.cs`,
  `tests/Backdafuckup.Web.Tests/AdExplorerDnsTests.cs`

## Public specifications

- [MS-DTYP] 2.4.6 SECURITY_DESCRIPTOR, 2.4.4 ACE types, 2.4.2 SID
- [MS-ADTS] 3.1.1.3.4.1.11 LDAP_SERVER_SD_FLAGS_OID, 5.1.3 security descriptors and inheritance, 6.1.1.2.6
  Extended-Rights, 6.1.1.2.2 Sites container
- [MS-GPOL] 2.2.2 gPLink, gPCWQLFilter
