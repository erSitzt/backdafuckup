# References for the In-App Manual and Context Help

## Inventory (sister project, same author, MIT)

These patterns are taken over. The code is ported with credit, not copied blindly.

- **Help topics per page:** `src/Inventory.Server/Services/HelpTopics.cs`.
  - `HelpTopic(Title, Intro, Tips, Section)`.
  - The topic is chosen by the first path segment, and by whether the URL has a detail segment.
  - The `Documentation` link points to a README section.
- **Help drawer:** `src/Inventory.Server/Components/Layout/MainLayout.razor`. It is a right-hand `MudDrawer` with:
  - intro and tips;
  - "How it fits together";
  - "Take the tour" and "Documentation".
- **Guided tour:**
  - `src/Inventory.Server/wwwroot/js/tour.js`: 103 lines, no library. It draws a mask, a click shield and a bubble (built with `textContent`). Esc and the arrow keys work. Steps whose element is hidden are skipped, and the result is stored in `localStorage`.
  - `src/Inventory.Server/Services/GuidedTour.cs`: `TourStep(Selector, Title, Text)`, with selectors of the form `[data-tour="…"]`.
- **Getting started:** `src/Inventory.Server/Components/Shared/GettingStarted.razor`. It has six steps, each marked done from the dashboard's counts. It shows "{0} of {1} done", and offers "Take the tour" and "Hide".
- **Tests:**
  - `tests/Inventory.Tests/HelpTopicsTests.cs`: topic by path.
  - `tests/Inventory.Tests/GuidedTourTests.cs`: every `MudNavLink` has a unique `data-tour`, and the steps follow menu order. The test parses `NavMenu.razor` with a regex.
  - `tests/Inventory.Tests/LocalizationTests.cs`: the model for a later German check.

Our differences from Inventory:
- The manual is served by our server, not linked to GitHub.
- The prose lives in Markdown, not in C#.
- Tips are shown per role.
- Every `@page` route must have a topic.
- "Tour seen" is stored per user on the server.

## backdafuckup

- **Layout and menu:**
  - `src/Backdafuckup.Web/Layout/MainLayout.razor`: app bar, left drawer, `MudMainContent`.
  - `src/Backdafuckup.Web/Layout/NavMenu.razor`: three menu variants (full, `ScopedOnly`, `SqlOnly`).
- **Page head:** `src/Backdafuckup.Web/Components/PageHeader.razor`. `App.razor` uses `FocusOnNavigate Selector="h1"`.
- **Roles in the console:**
  - `src/Backdafuckup.Web/Components/RoleGate.razor`;
  - `src/Backdafuckup.Web/Services/RoleNeeds.cs`;
  - `src/Backdafuckup.Web/Services/AuthState.cs`: `Can`, `HasScopedAtLeast`, `SqlOnly`, `ScopedOnly`;
  - `src/Backdafuckup.Contracts/Roles.cs`.
- **Per-user and global settings:**
  - `src/Backdafuckup.Server/Home/HomeLayouts.cs`: `UserPreferences` by key for a user's layout, `Settings` for the default of everyone.
- **Home cards:**
  - `src/Backdafuckup.Contracts/Home.cs` (`HomeCards`);
  - `src/Backdafuckup.Web/Components/Home/HomeCard.razor`;
  - `src/Backdafuckup.Server/Home/HomeService.cs`.
- **Endpoint roles:**
  - `src/Backdafuckup.Server/Security/EndpointRoles.cs`;
  - the enforcing test `tests/Backdafuckup.Server.Tests/ApiIntegrationTests.Roles.cs`.
- **Embedded resources:**
  - `src/Backdafuckup.Kubernetes/Backdafuckup.Kubernetes.csproj` (`Platforms/platforms.json`, read with `GetManifestResourceStream`).
- **Static files:** the server serves the client with `MapStaticAssets()`. Anything in `wwwroot` of the Web project is public. The manual is therefore served through the API, not as static files.
- **Web tests:** `tests/Backdafuckup.Web.Tests`, using bUnit with a `FakeApi` per file and `TestAuth.SignedIn`. Example: `PoolsPageTests.cs`.
- **Today's manual:** `docs/admin-guide.md`. It is absorbed into `docs/manual/`, and its internals move to `docs/internals.md`.
