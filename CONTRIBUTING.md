# Contributing to backdafuckup

Thanks for your interest in contributing!

## Contributor License Agreement (CLA)

backdafuckup is licensed under AGPL-3.0. To keep the option of offering the code under additional licences
(dual licensing) and to be able to defend the project legally, every contributor must sign a
Contributor License Agreement before a pull request can be merged.

> **Draft:** the CLA text and the signing process (e.g. a CLA bot on pull requests) are not final yet and
> are pending legal review. Until then, external contributions cannot be merged.

## Ground rules

- **Integration policy:** only publicly documented APIs. Open-source dependencies are fine if they are
  compatible with AGPL-3.0. Never add code, binaries or tools that are only obtainable through a purchased
  product (for example components of commercial backup products or VMware VDDK), partner-gated SDKs, or undocumented protocols.
- Never commit anything from `research/` (proprietary reference material, excluded via `.gitignore`).
- Add every new dependency to `Directory.Packages.props` **and** `THIRD-PARTY-NOTICES.md`.
- Code: .NET 10, nullable enabled, warnings are errors, async I/O with a trailing `CancellationToken`.
- Tests: xUnit. Categories `Unit`, `Integration` (needs Docker) and `Lab` (needs a real XCP-ng pool, opt-in).

## Releasing

A release is a tag `vX.Y.Z` on `main`; `.github/workflows/release.yml` builds and publishes it.

1. Make sure `VersionPrefix` in `Directory.Build.props` is the version to release. The workflow refuses a tag that
   differs from it or that is not on `main`.
2. Optionally, run the workflow by hand first (**Actions → release → Run workflow**): a dry run builds everything and
   keeps the files as workflow artifacts, without a release. Unticking **Run the tests** checks only the packages, the
   signing and the setup, in minutes instead of most of an hour; a tag always runs the tests.
3. Tag and push: `git tag v0.3.0 && git push origin v0.3.0`. A tag with a suffix (`v0.4.0-rc1`) becomes a prerelease,
   which the servers' update check leaves out.
4. After the release, move `VersionPrefix` to the next version.

Signing needs the repository secrets `SIGNING_CERT_PFX` (the PFX file as Base64) and `SIGNING_CERT_PASSWORD`, for the
certificate in `installer/signing/`; without them, the release is built unsigned.
