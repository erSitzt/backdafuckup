# References for GitHub releases with a Windows setup

## erSitzt/inventory (sibling project, same owner)

- **Release workflow:** `.github/workflows/release.yml` — tag `v*`, windows-latest, tests, publish win-x64
  self-contained, certificate guard against `installer/signing/*.cer`, signing, Inno Setup via Chocolatey, ZIP,
  `SHA256SUMS.txt` (lowercase `hash  name`), `gh release create --generate-notes`, `--prerelease` for a suffix.
- **Setup:** `installer/inventory.iss` — fixed AppId, German and English, silent parameters read with `{param:…}`,
  fresh install vs. update by `sc query`, `PrepareToInstall` stops the service (60 s, then `taskkill`), data folder
  ACLs with `icacls`, `appsettings.json` only if missing, `sc failure` restarts, netsh rule, uninstall asks before
  deleting ProgramData and never does so silently.
- **Signing:** `installer/sign.ps1` — PFX from a Base64 secret into the runner's temp folder, newest signtool from the
  Windows Kits, SHA-256 with an RFC 3161 timestamp, the PFX deleted in `finally`.
- **Update check:** `src/Inventory.Remoting/GitHubReleaseSource.cs` (`releases/latest`, which leaves prereleases out),
  `src/Inventory.Data/Services/UpdateService.cs` (6 h throttle, dev builds skipped, errors keep the last result),
  `src/Inventory.Core/SemVer.cs`, the app bar button in `MainLayout.razor`, the updates section of `Settings.razor`.
  Only the check is taken over; the self-update part (`ApplyAsync`, `SelfUpdate.cs`) is not.

## backdafuckup

- **Deploy from Linux:** `scripts/deploy/bdfu_deploy.py` — `postgres` (EDB binaries, initdb, `pg_ctl register`, role
  and database) and `install` (busy check through the catalog, swap with rollback, service with a PostgreSQL
  dependency, firewall rule `backdafuckup 9555`, health check `/health`); `scripts/deploy/update-windows.sh` (publish
  plus `agent/`, `proxy/`, `mover/`).
- **Packages the server serves:** `Agents/AgentPackages.cs`, `Proxies/ProxyPackage.cs`, `Movers/MoverImage.cs` (folders
  next to the executable).
- **Builds:** `scripts/build-agent.sh` (with `native/bdfu-vss/build.sh` in Docker; signs with osslsigncode when
  `SIGNING_CERT_PFX` is set), `build-proxy.sh`, `build-mover.sh`, `build-tape-agent.sh`, `build-tape-recover.sh`.
- **Windows service script:** `deploy/windows/install-service.ps1` (NFS firewall rules for instant recovery; its rule
  name differs and gets aligned).
- **Version:** `Directory.Build.props` (`VersionPrefix`), `Hosting/ProductInfo.cs`, `/api/about`,
  `Web/Layout/MainLayout.razor`, `Web/Pages/About.razor`.
- **CI:** `.github/workflows/ci.yml` (unit tests on Ubuntu and Windows, integration tests with Testcontainers).
