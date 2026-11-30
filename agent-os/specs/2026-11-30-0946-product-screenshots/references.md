# References for Product Screenshots

## Integration harness

- **Location:** `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.cs`
- **Relevance:** hosts the real server with `WebApplicationFactory<Program>` and swaps every external system for a fake
  (`FakeXenPool`, `FakeVcenter`, `FakeKubernetesApi`, `FakeTapeHost`, `FakeAlletra`, `FakeVolumeSpace`, object store).
- **Key patterns:** the `ConfigureTestServices` block; settings that keep timers quiet; how pools, vCenters and clusters
  are added through the API.

## Fakes

- **Location:** `tests/Backdafuckup.Testing/` (Xapi, Vim, Kubernetes, Tape, Arrays, ObjectStores)
- **Relevance:** the demo's external systems.

## Catalog

- **Location:** `src/Backdafuckup.Server/Data/Entities.cs` and the other `*Entities.cs`
- **Relevance:** the shapes of sessions, tasks, samples, restore points and space samples written as history.

## Manual

- **Location:** `src/Backdafuckup.Server/Help/ManualLibrary.cs`, `src/Backdafuckup.Server/Api/HelpEndpoints.cs`,
  `tests/Backdafuckup.Server.Tests/ManualContentTests.cs`
- **Relevance:** where image links are rewritten and served, and where the content rules are tested.

## Console checks with Playwright

- **Pattern:** the Playwright Python image `mcr.microsoft.com/playwright/python:v1.49.1-noble`, `--network host`,
  `wait_until="load"` plus a pause, because some pages poll and never reach network idle.
