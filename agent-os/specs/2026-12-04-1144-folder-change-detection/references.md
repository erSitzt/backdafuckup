# References for Change Detection in Folder Backups

## In this codebase

### The folder walk and its unchanged check

- **Location:**
  - `src/Backdafuckup.Agent.Core/Machine/FolderTreeWalker.cs` (`WriteFile`);
  - `PreviousTree.cs` (`PreviousTreeFile.Matches`, `BDFUPRV1`);
  - `TreeStreamWriter.cs`.
- **Relevance:** the check gains the stamp; the stream gains the `M` record; the previous tree gains v2.

### The Windows folder source

- **Location:** `src/Backdafuckup.Agent/Machine/WindowsFolderSource.cs`.
- **Relevance:**
  - It enumerates the shadow copy with `GetFileInformationByHandleEx(FileIdBothDirectoryInfo)`, which gives file id, times and size per entry; the stamp is read next to it.
  - Its handle and device conventions are the pattern for the volume handle that `FSCTL_GET_NTFS_FILE_RECORD` needs.

### Listings and the previous tree on the server

- **Location:**
  - `src/Backdafuckup.Core/Repository/FileTree.cs` (`FileTreeEntry`, `FileTreeEntryFlags`, `FileTreeListing` `BDTL` v1);
  - `src/Backdafuckup.Core/DataMover/MoverTree.cs` and `MoverPrevious.cs`;
  - `src/Backdafuckup.DataMover/FileTreeBuilder.cs` and `FileTreeBase.cs`.
- **Relevance:** `BDTL` v2 with the optional stamp, the builder storing stamps, the previous tree carrying them back to the agent.

### The stamp itself

- **Location:** `src/Backdafuckup.Agent.Core/Machine/NtfsRecordStamp.cs` (new), `FolderStamps.cs` (new).
- **Relevance:** the record masking and digest, platform-independent and tested on records built after the public layout. The file-level restore reads NTFS through an open-source library (`src/Backdafuckup.FileLevel/NtfsGuestFileSystem.cs`); the stamp does not use it, as it needs only the record header and two attribute layouts.

### Job settings for computers

- **Location:**
  - `ComputerBackupSettingsDto` (folders, exclude masks);
  - the job editor's computer section;
  - `docs/manual/computers.md`.
- **Relevance:** "Always read" and "Read all files every (days)" sit next to the exclude masks.

## Public sources

- **Microsoft Learn:**
  - `FSCTL_GET_NTFS_FILE_RECORD`, `NTFS_FILE_RECORD_INPUT_BUFFER`/`OUTPUT_BUFFER`;
  - `FSCTL_READ_FILE_USN_DATA`, `USN_RECORD_V2`/`V3`;
  - `FSCTL_QUERY_USN_JOURNAL`;
  - `FILE_BASIC_INFORMATION`: a handle can stop the file system from updating times by setting them to -1, which explains the frozen timestamps of hives.
- **Microsoft Learn, registry:** the `hivelist` key under `HKLM\SYSTEM\CurrentControlSet\Control`, and hive files with their `.LOG1`/`.LOG2` logs.
- **On-disk NTFS layout:** open documentation of the MFT record, its header and the `$STANDARD_INFORMATION` and `$FILE_NAME` attributes. Used only as layout facts; no code taken.
