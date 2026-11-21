# Home screen – plan (as built)

1. **Contracts:** `Contracts/Home.cs`:
   - card ids (`HomeCards`), styles, densities;
   - `HomeLayoutDto` / `HomeLayoutStateDto`;
   - `HomeDto` with one section per card;
   - `RunJobDto.Objects`.
2. **Data:** `user_preferences`, `repository_space_samples` (migration `HomeLayoutsAndSpaceHistory`).
3. **Server:**
   - `Home/HomeService` (sections, needs attention);
   - `Home/HomeLayouts` (per user, default, normalizing);
   - `Home/RepositorySpaceHistory` (`SpaceGrowth`, `RepositorySpaceSampler`);
   - `Engine/ScheduleOutlook`;
   - `ScaleOutWindows.CurrentOrNext`;
   - `Api/HomeEndpoints`;
   - the retry of named objects in `SessionQueue` / `BackupSessionRunner`.
4. **Console:**
   - `Pages/Dashboard.razor` (four styles, live and minute refresh);
   - `Pages/HomeCustomize.razor`, `Pages/Wall.razor`;
   - `Components/Home/*` (one component per card, `WallBoard`, `HomeUi`);
   - `wwwroot/css/home.css`;
   - `MainLayout` without chrome for `/wall`.
5. **Tests:**
   - server: `ApiIntegrationTests.Home.cs` (layouts per user and default, sections, attention, outlook, time line,
     growth, retry), `HomeUnitTests.cs`;
   - console: `HomeTests.cs`.
6. **Docs:** admin guide "Home".
