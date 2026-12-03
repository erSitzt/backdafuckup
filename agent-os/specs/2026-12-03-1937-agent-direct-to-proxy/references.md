# References for Computer Agents Sending Directly to the Proxy

## Similar Implementations

### Computer backup protocol (hash first)

- **Location:** `src/Backdafuckup.Agent.Core/Machine/MachineBackupRunner.cs`, `src/Backdafuckup.Agent.Protocol/MachineProtocol.cs`,
  `src/Backdafuckup.Server/Computers/MachineBackupEndpoints.cs`, `MachineBackups.cs`, `ComputerProvider.cs`,
  `src/Backdafuckup.DataMover/DiskBackupPipeline.Prehashed.cs` (`PrehashedSink`)
- **Relevance:** the flow that is split: offers stay on the server, chunk uploads move to the proxy.
- **Key patterns:** `BDCK` records made on the agent (`ChunkRecord`), `BDFO`/`BDFN` offers, `BDFC` uploads, `ThrottleAsync`,
  `PrehashedSink.ReceiveAsync`/`Complete`, audit chunks.

### Proxy data port and lent writers

- **Location:** `src/Backdafuckup.Proxy/ProxyDataPort.cs`, `src/Backdafuckup.Storage/Remote/RepositoryHost.cs`
  (`GrantWriter`, `Claim`, `HandleLentAsync`), `src/Backdafuckup.Storage/Remote/ProxyDataPreamble.cs`,
  `src/Backdafuckup.Server/Proxies/ProxyMovers.cs`, `ProxyAgents.DataPort`
- **Relevance:** the port, its TLS key pin, the one-time token and the lent writer are reused as they are.
- **Key patterns:** token claimed once per connection, revoked with the writer; the proxy decodes and checks every record.

### Fallbacks

- **Location:** `src/Backdafuckup.Server/Engine/BackupSessionRunner.cs` (proxy-to-proxy fallback, `DirectSourceMemory`),
  `src/Backdafuckup.Server/Copy/CopyPaths.cs` (`Push` with fallback through the server)
- **Relevance:** how a failed direct path is logged and the data goes on through the server.

### Address choice and data path view

- **Location:** `src/Backdafuckup.Core/Proxies/HostInterfaces.cs` (`For`, `Nearest`, `SubnetOf`),
  `src/Backdafuckup.Server/Engine/DataPathInterfaces.cs`
- **Relevance:** order the proxy's endpoints by the computer's subnets; show the path actually taken.

### Folder backups

- **Location:** `src/Backdafuckup.Agent.Core/Machine/` (`FolderTreeWalker`, `TreeStreamWriter`, `PreviousTree`),
  `src/Backdafuckup.DataMover/FileTreeBuilder.cs`
- **Relevance:** P3 moves the chunking from `FileTreeBuilder` to the agent with the same boundaries.

### Tests

- `tests/Backdafuckup.Server.Tests/FakeComputerAgent.cs` (real `MachineBackupRunner` on an in-memory platform),
  `ApiIntegrationTests.Computers.cs`, `ApiIntegrationTests.ProxyToProxy.cs`,
  `tests/Backdafuckup.Proxy.Tests/ProxyDataPortTests.cs`, `tests/Backdafuckup.Storage.Tests/LentWriterTests.cs`
