# References for the German Manual

## Similar Implementations

### The manual loader

- **Location:** `src/Backdafuckup.Server/Help/ManualLibrary.cs`
- **Relevance:** loads `docs/manual` per language (`For(lang)`, file-by-file merge with English, cache per language),
  parses chapters, page help, glossary and tour, resolves links and anchors.
- **Key patterns:** the Markdig pipeline with `UseAutoIdentifiers(GitHub)` and `DisableHtml`; ids read back from the
  headings; `Check` reports problems per language.

### Help endpoints and the tour state

- **Location:** `src/Backdafuckup.Server/Api/HelpEndpoints.cs`
- **Relevance:** `bundle`, `chapters`, `search` take `lang`; `/tour` stores a per-user flag in `UserPreferences`.
- **Key patterns:** the per-user preference read and write, to copy for `help.language`.

### Per-user home layouts

- **Location:** `src/Backdafuckup.Server/Home/HomeLayouts.cs`
- **Relevance:** another per-user preference (JSON under a key).

### The console's help state

- **Location:** `src/Backdafuckup.Web/Services/HelpState.cs`
- **Relevance:** loads the bundle once and caches chapters; gets the language and a reload.

### The Account page

- **Location:** `src/Backdafuckup.Web/Pages/Account.razor`
- **Relevance:** gets the "Manual language" card.

### Audiences and groups

- **Location:** `src/Backdafuckup.Contracts/Help.cs`
- **Relevance:** `HelpAudiences.FromHeading` maps page-help sections by English text; `Display` labels for audiences and
  groups.

### Tests

- **Location:** `tests/Backdafuckup.Server.Tests/ManualContentTests.cs`, `ManualLibraryTests.cs`
- **Relevance:** the content checks (links, terms, tour stops, getting-started targets, addresses) to run per language,
  and the translation test to extend.

### The help spec

- **Location:** `agent-os/specs/2026-11-29-1617-in-app-help/`
- **Relevance:** decided that German comes as a copy of the manual folder with English fallback.
