# References for Known Folders and OneDrive

## In this codebase

### Folder snapshot on the agent

- **Location:** `src/Backdafuckup.Agent/Machine/WindowsMachinePlatform.cs` (`TakeFolderSnapshot`).
- **Relevance:** resolves the job's folders to volumes and trees; the known folders join the list there.

### The Windows folder source and the walk

- **Location:** `src/Backdafuckup.Agent/Machine/WindowsFolderSource.cs` (`Entry`, FILE_ID_BOTH_DIR_INFO attributes at
  56), `src/Backdafuckup.Agent.Core/Machine/FolderTreeWalker.cs` (`FolderEntry`, `FolderTreeCounts`).
- **Relevance:** online-only files are recognised from the listing's attributes and left out of the walk.

### Hive access

- **Location:** `WindowsFolderSource` (`hivelist`), `src/Backdafuckup.Agent.Core/Machine/AlwaysRead.cs`.
- **Relevance:** existing registry reads on the agent; the profile hives follow the same care.

### Protocol and endpoints

- **Location:** `src/Backdafuckup.Agent.Protocol/MachineProtocol.cs` (`MachineBackupRequest`, capabilities,
  `MachineSnapshotReport`), `src/Backdafuckup.Server/Computers/MachineBackupEndpoints.cs` (tree endpoints),
  `ComputerProvider.cs` (request, report warnings, capability checks).

### Settings and editor

- **Location:** `src/Backdafuckup.Server/Data/ComputerEntities.cs` (`ComputerBackupSettings`),
  `src/Backdafuckup.Contracts/Computers.cs` (`ComputerBackupSettingsDto`), `src/Backdafuckup.Web/Pages/JobEditor.razor`.

### Tests

- **Location:** `tests/Backdafuckup.Server.Tests/FakeComputerAgent.cs`, `ApiIntegrationTests.Computers.cs`,
  `tests/Backdafuckup.DataMover.Tests/StampedFolderTreeTests.cs` (walker tests).

## Public sources

- Microsoft Learn: `KNOWNFOLDERID`, "User Shell Folders" registry values, `RegLoadAppKey`, file attribute constants
  (`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`, `FILE_ATTRIBUTE_RECALL_ON_OPEN`, `FILE_ATTRIBUTE_OFFLINE`), Cloud Files API
  overview (placeholders, hydration).
