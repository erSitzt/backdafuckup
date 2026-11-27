# References for S3 Repositories

## Directory repositories

- **Location:** `src/Backdafuckup.Storage/LocalDirectoryRepository*.cs`, `PackStore.cs`, `Packs.cs`, `PackFormat.cs`,
  `PackSegment.cs`, `ChunkCodec.cs`, `ChunkIndexFormat.cs`, `ChunkMarkSet.cs`
- **Relevance:** the repository semantics S3 must keep: writers, protected sets and late marks, commit, pins, GC
  (mark, safety window, repack), verify, recovery at open, the open report.
- **Key patterns:** packs that describe themselves (trailer, footer, `Salvage`); index segments with fan-out and bloom
  filter; read plans as runs of records; `SealForCommitAsync` seals the packs a writer depends on; GC's repack by dead
  share, capped per run; readers look a chunk up again when its pack vanished after a repack.

## Repositories on proxies

- **Location:** `src/Backdafuckup.Storage/Remote/` (`RemoteRepository`, `RepositoryHost`, `RemoteProtocol`),
  `src/Backdafuckup.Proxy/ProxyRepositoryRole.cs`, `src/Backdafuckup.Server/Proxies/`
- **Relevance:** an S3 repository held by a proxy: the open arguments, the capability in the hello, the host's
  repositories by the server's id, copy paths on one proxy and proxy to proxy.

## Copy jobs and moves

- **Location:** `src/Backdafuckup.Core/Repository/RepositoryCopier.cs`, `src/Backdafuckup.Server/Copy/`,
  `src/Backdafuckup.Server/ScaleOut/ChainMover.cs`
- **Relevance:** the main writer into an S3 repository at first; uses only the transfer interfaces, batched reuse,
  imports, a quick verify after each copy.

## Server: repositories, credentials

- **Location:** `src/Backdafuckup.Server/Engine/EngineInfrastructure.cs` (`RepositoryManager.OpenAsync`),
  `Api/InfrastructureEndpoints.cs` (create, import, gc, delete, list), `Engine/RepositoryVolumes.cs`,
  `Data/Entities.cs` (`BackupRepositoryEntity`, `RepositoryKind`, `Credential`, `CredentialKind`),
  `Data/DataServices.cs` (`CredentialProtector`), `Arrays/StorageSystems.cs` (a credential's create, update and use)
- **Relevance:** where the new kind is dispatched, stored and shown; how secrets are kept and never returned.

## Pinned TLS

- **Location:** the clients that accept unknown certificates only by a pinned SPKI SHA-256 (storage arrays, XAPI,
  vCenter)
- **Relevance:** the `HttpClientFactory` of the S3 client follows the same rule and error text.

## Test containers

- **Location:** `tests/Backdafuckup.Testing/KeycloakTestServer.cs`, `tests/Backdafuckup.Storage.Tests/RepositoryContractTests.cs`
- **Relevance:** the pattern for `RustFsTestServer` and `SiloTestServer`; the contract tests get object-store
  subclasses (fake, RustFS, SILO).
