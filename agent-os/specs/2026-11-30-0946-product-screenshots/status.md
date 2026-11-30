# Status: Product Screenshots

Done on 2026-11-30; deployed on the test server (`e93adb0`). Commits: `566130d` spec, `a0fed9b` volume probe, `12f1e1d` console fixes, `29c89f8` pictures in the manual, `0103e76` demo and script, `764df87` README and chapters, `e93adb0` pictures taken again.

| Task | Notes |
|---|---|
| 1 Spec | This folder, roadmap entry. |
| 2 Demo instance | `tests/Backdafuckup.Demo`. The server runs through `WebApplicationFactory` on Kestrel (localhost:9600) with PostgreSQL in a container and the fake XCP-ng pool, tape host and volumes. **Set up through the API:** the administrator, four users, two object groups with roles, credentials, the pool (named and sized through `FakeXenPool.Update`), a repository and five jobs. **Written into the catalog:** 14 nights of sessions with log lines, metrics, data paths and samples; restore points; space samples; a restore, a file restore and maintenance; six SQL Server databases with snapshot fulls and log backups every 15 minutes; an S3 repository with a copy job and its copies. The scheduler is held (`Engine:SchedulerInterval`), so nothing runs against the fakes. |
| 3 Script | `scripts/screenshots.sh` builds and starts the demo and runs `scripts/screenshots/shoot.py` in the Playwright image. Each page waits for its title and for the progress bars to go. Pictures are saved with a 256-colour palette (916 KB for 14). A guard refuses a picture whose page text shows an IPv4 address outside the documentation ranges. |
| 4 Pictures in the console's manual | Embedded as `manual/images/*.png` and served by `GET /api/help/images/{name}` (signed-in users, known names only). `ManualLibrary` rewrites `images/x.png` and reports unknown pictures and missing alt text. A content test checks: every picture is embedded and used by a chapter or the README; every README picture exists. |
| 5 Manual and README | 14 pictures in 11 chapters. README rewritten: pitch, gallery of 12 pictures with captions, features by area, requirements, the demo, development. |
| 6 Check, deploy | Full suite 1136 of 1140 run: the four instant-recovery tests failed for lack of disk space (4.6 GB free), as before. Deployed; the console's manual shows the pictures. |

**Changes to the product along the way:**
- `RepositoryVolumes.Probe` reads a directory repository's space through `IVolumeSpace`, like scale-out extents already did, instead of `DriveInfo` directly. Behaviour is unchanged; the demo and tests can now give the space.
- The SQL timeline names the date at midnight on ranges over a day (it showed "00:00" for every day).
- Home and the status wall say "tomorrow at 00:30" (they said "at tomorrow 00:30").

**Extended the same day (user: "ja"):** the demo also has a vCenter (the fake lab, renamed: two ESXi hosts, a shared
datastore, five VMs with sparse disks), a Kubernetes cluster (five namespaces, Ceph RBD claims) and a tape library
(LTO-9 cartridges, an encrypted weekly pool, a tape job), all connected through the API, with their nightly sessions:
HotAdd through the backup proxy for vSphere, the mover for Kubernetes, two Saturdays of tape copies. New pictures: the
job list, a vSphere session with the proxy in its data path, the tape library.

**Limits of the demo:**
- The repository is shown at `/srv/backup/primary`. It is opened at its temporary directory before that, and stays open;
  its storage format cell stays empty.
- Restore points have no data: browsing files, publishing, restores fail in the demo; the pictures show pages and dialogs.
- No proxy agent runs: the proxy appears only in the vSphere sessions' data paths, the Backup Proxies page is empty.
- The demo's Kubernetes page warns that the mover image is not in a registry (the demo has none). On the user's
  suggestion the Kubernetes pictures come from a real kind cluster instead: three demo namespaces (`kind-demo.yaml`),
  connected to the test installation as `k8s-shop` through the agent and backed up there twice. Then a Service was
  deleted and a Deployment scaled so that the comparison shows changes. `shoot-kubernetes.py` takes only the cluster's
  own panel and pages, and refuses a picture whose text shows a name of a local deny list or a non-documentation
  address. Pictures: `kubernetes-cluster.png`, `namespace-restore.png`, `namespace-objects.png`.
- Physical computers are not in the demo.
