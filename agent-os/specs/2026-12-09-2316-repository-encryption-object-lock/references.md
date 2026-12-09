# References for Repository Encryption and S3 Object Lock

## Similar Implementations

### Tape encryption

- **Location:** `src/Backdafuckup.Tape/Crypto/TapeKeys.cs`
- **Relevance:** the key derivation (Argon2id), the fingerprint, the per-set HKDF key, the AES-256-GCM record cipher
  and the key file. Repository keys reuse the KEK, the fingerprint and the key file; the per-repository master key is
  derived like a per-set key.
- **Key patterns:** derived keys travel to proxies, never the KEK; the label stores the KDF parameters, so a key can
  be added again by its passphrase.

### The key list

- **Location:** `src/Backdafuckup.Server/Tape/TapeCatalogService.cs`, `src/Backdafuckup.Server/Data/TapeEntities.cs`
  (`TapeKeyEntity`), the tape key endpoints.
- **Relevance:** becomes the shared list for tape and repositories; "add existing key by passphrase" tries the KDF
  parameters of labels and, new, of repository descriptors.
- **Key patterns:** `ProtectedKek` through `CredentialProtector`; the key file is offered once.

### The storage layer

- **Location:** `src/Backdafuckup.Storage/LocalDirectoryRepository*.cs`, `PackStore.cs`, `PackFormat.cs`,
  `PackSegment*.cs`, `ChunkCodec.cs`, `ChunkIndexFormat.cs`
- **Relevance:** the only code that writes data at rest, in the server, the proxy agent and the tape recovery tool.
- **Key patterns:** `PackAppender.Append`, `SealAsync`, `ReadStored`, `PlanRead`/`ReadRunAsync`; the BDCK flag bit 0
  reserved for "encrypted"; manifest last.

### The S3 layer

- **Location:** `src/Backdafuckup.Storage/ObjectStoreBackend.cs`, `ObjectStore.cs`, `ObjectStoreRepository.cs`,
  `src/Backdafuckup.Storage.S3/S3ObjectStore.cs`, `src/Backdafuckup.Server/Engine/ObjectStoreRepositories.cs`
- **Relevance:** every object operation, the probe, the lease, the sync at open and the leftovers cleanup.
- **Key patterns:** put-if-absent for manifests; packs not kept in the cache; `IObjectStore` with the fake and the
  test container.

### Repositories on proxies

- **Location:** `src/Backdafuckup.Storage/Remote/RepositoryHost.cs`, `RemoteProtocol.cs`, `RemoteRepository.cs`,
  `src/Backdafuckup.Core/Proxies/IProxyPool.cs`, `src/Backdafuckup.Server/Engine/EngineInfrastructure.cs`
- **Relevance:** keys travel in `OpenArgs`/`CreateArgs`; capabilities decide what a proxy may hold.
- **Key patterns:** `ObjectStoreArgs` for S3 secrets; `TapeArchiveArgs.Key` as a derived key.

### Transfers

- **Location:** `src/Backdafuckup.Core/Repository/RepositoryCopier.cs`, `src/Backdafuckup.Storage/LocalDirectoryRepository.Transfer.cs`,
  `src/Backdafuckup.Server/Tape/TapeSetWriter.cs`, `src/Backdafuckup.Proxy/ProxyTapeArchives.cs`
- **Relevance:** copies, tape and chain moves move records and files verbatim; with encryption they move the exchange
  form.

### The S3 spec

- **Location:** `agent-os/specs/2026-11-27-0924-s3-repositories/`
- **Relevance:** the layout, the lease, manifest-last, the lab with RustFS; it named this spec as the next one.
