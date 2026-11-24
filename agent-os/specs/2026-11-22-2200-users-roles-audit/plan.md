# Users, Roles and Audit — Plan

## Context

Today every account that signs in can do everything: there is one role, *Administrator*, and every endpoint only asks for a sign-in. The server needs more than one kind of user (people who restore, people who run jobs, people who only look), sign-in with the company directory and with an identity provider, and a record of who did what. Decisions and scope: `shape.md`.

## What the code allows (verified 2026-11-22)

- **Identity with roles is in place.** `AppDbContext` is an `IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>`; `Program.cs` registers `AddIdentityCore<AppUser>().AddRoles<IdentityRole<Guid>>()`. The setup creates the role `Administrator` and the first user in it (`Api/AuthEndpoints.cs`, `AuthEndpoints.AdministratorRole`). `GET /api/auth/me` already returns the roles (`CurrentUserDto(UserName, Roles)`).
- **One policy for everything.** `Program.cs` sets the default and the fallback policy to `fullAccess` (signed in, and not a metrics-only token). No endpoint names a policy; `HomeEndpoints` checks `Administrator` inline for the shared home layout. So every endpoint is reachable by every signed-in user.
- **API tokens already carry the user's roles.** `ApiTokenAuthenticationHandler` (`Api/ApiTokens.cs`) loads the user's roles into `ClaimTypes.Role` claims and marks the request (`TokenClaim`, `ScopeClaim` full | metrics). A role check on an endpoint therefore applies to tokens without more work. A locked-out user's tokens fail already.
- **Scheme selector.** `AddAuthentication(ApiTokens.SelectorScheme)` forwards to the token scheme when `Authorization: Bearer bdfu_…` is present, else to the Identity cookie (`bdfu.auth`, 12 h sliding, 401/403 instead of redirects).
- **Machine endpoints stay outside user roles.** `/api/agent/*` (guest agents, `AgentService.AuthenticateAsync` with the agent key), `/api/agent/machine-backups/*`, `/api/agent/movers/*`, `/api/agent/clusters/*`, `/api/agent/tape-hosts/*` and `/api/agent/proxies/*` are `AllowAnonymous` at the HTTP level and check their own keys (44 endpoints). They are not touched.
- **CSRF:** `CsrfHeaderMiddleware` (`Api/OperationEndpoints.cs`) asks cookie requests that change something for `X-BDFU-Request`; unchanged.
- **SignalR:** `LiveHub` at `/hubs/live` (session and dashboard updates) is reached through the fallback policy.
- **Who started what is partly recorded:** `SessionEntity.TriggeredBy` holds the user name; file-restore mounts and download tokens are per user (`FileRestoreMounts.ForUser`); API tokens and home layouts are per user.
- **No audit trail.** Token creation and deletion are written to the server log only. Serilog writes to the console and to daily text files (`Program.cs`).
- **LDAP library at hand:** `System.DirectoryServices.Protocols` is in `Directory.Packages.props` (the Windows agent binds with it in `Agent/WindowsAdEnvironment.cs`, signing and sealing on).
- **Certificate pinning pattern:** `Core/Hypervisor/Model.cs` `PinnedCertificate(HostAddress, SpkiSha256, Sha256Thumbprint, Pem)`; connections keep a pinned thumbprint and show it at the probe.
- **Console:** `Web/Services/AuthState.cs` exposes `User` (`CurrentUserDto` with `Roles`); `ApiClient` raises `Unauthorized` on 401 and throws `ApiException` (shown as a snackbar) on 403. `Web/Layout/NavMenu.razor` has the *Administration* group where *Users & Roles* and *Audit Log* go.
- **Housekeeping:** `JobScheduler.TickAsync` (`Engine/EngineServices.cs`) deletes sessions older than `Engine:SessionHistoryDays` (180); the audit purge goes beside it.

## 1. Roles

Four fixed roles, global (no object scoping), each including the rights of the one before:

| Role (Identity name) | May |
|---|---|
| **Read-only** (`ReadOnly`) | See everything that is not a secret or restored data: jobs, sessions and their logs, restore points, inventory, infrastructure, SQL catalog, tape catalog, instant recoveries, metrics, the live updates. |
| **Restore operator** (`RestoreOperator`) | Plus every kind of restore: whole VM, namespace, cluster, computer as VM, files (browse, download, restore), SQL Server (restore, publish, export, download), Active Directory objects, from tape, instant recovery (start, migrate, stop); stop its own kinds of sessions. |
| **Operator** (`Operator`) | Plus running things: start jobs and tape jobs, enable or pause jobs, stop any session, verify restore points, rescans and tests, tape library actions and media states. |
| **Administrator** (`Administrator`) | Plus every change: jobs, connections, repositories, credentials, proxies, agents, storage systems, tape setup, settings, users and roles, sign-in sources, the shared home layout, deleting restore points; reading secrets (enrollment secret, setup manifests). |

- A user has **one** role. A directory user in several mapped groups gets the highest.
- **Policies** (`Server/Security/Policies.cs`): `ReadOnly` (any of the four roles), `Restore`, `Operate`, `Administer`, built with `RequireRole`. The metrics-only token scope stays as it is (only `/metrics`).
- **Deny by default:** the fallback policy becomes `Administer`. Every endpoint states its policy (`RequireAuthorization(Policies.X)`), group by group. An endpoint someone forgets is admin-only, not open. A test walks the `EndpointDataSource` and fails for any endpoint that names neither a policy nor `AllowAnonymous`.
- **Session stop:** the endpoint needs `Restore`; the handler lets a Restore operator stop only restore-kind sessions (restore, file restore, SQL restore/publish/export, AD restore, instant recovery) and answers 403 naming the session's kind otherwise.
- **SignalR:** `MapHub<LiveHub>(…).RequireAuthorization(Policies.ReadOnly)`.
- **Tokens:** unchanged mechanism; a token acts with its user's current role (roles are read at each token request, as today). A read-only user's token cannot run a job.
- **403 answers name the role:** an `IAuthorizationMiddlewareResultHandler` writes problem details: "Your role Read-only does not allow POST /api/jobs/{id}/run; it needs Operator."
- **Migration:** the four roles are created at startup if missing. Every existing user keeps `Administrator`: all of them are administrators today, so no script or token loses a right.

## 2. Endpoint inventory

237 HTTP endpoints were found (`grep Map(Get|Post|Put|Delete|Patch)` and the `MapGroup` prefixes in `src/Backdafuckup.Server`). Minimum role per endpoint:

| Minimum role | Endpoints |
|---|---|
| Anonymous (setup, sign-in) | 3 |
| Any signed-in user (own tokens, own home screen, me, sign-out, about) | 10 |
| Read-only | 55 |
| Restore operator | 39 |
| Operator | 16 |
| Administrator | 70 |
| Machine keys (agents, proxies, movers, cluster and tape agents), outside user roles | 44 |

Outside the table: `/health`, `/openapi/*` and the console's static files stay anonymous; `/metrics` keeps its policy (metrics token or any signed-in user); `/api-docs` and `/hubs/live` need Read-only.

**Dangerous for Read-only**, therefore Restore operator or Administrator (marked in the table's note column): file content, zips and database files from restore points; file and folder names of guests (opening a mount); Active Directory objects of a backup; Kubernetes objects as backed up or compared with the live cluster (Secrets included); SQL Server exports, download links and downloads; and secrets: `GET /api/agents/settings` and `GET /api/agents/package` (the enrollment secret), `GET /api/kubernetes/setup.yaml` (cluster agent token), `POST /api/tape/agents/{id}/token`. Credential lists show names and user names only (no secret) and stay Read-only.

The full list (machine-key endpoints left out):

| Area | Endpoint | Minimum role | Note |
|---|---|---|---|
| about | `GET /api/about` | Signed-in |  |
| ad | `GET /api/ad/explores` | Restore operator |  |
| ad | `POST /api/ad/explores` | Restore operator | opens a directory backup |
| ad | `DELETE /api/ad/explores/{id:guid}` | Restore operator |  |
| ad | `GET /api/ad/explores/{id:guid}` | Restore operator |  |
| ad | `GET /api/ad/explores/{id:guid}/objects/{guid:guid}` | Restore operator | directory object attributes |
| ad | `POST /api/ad/explores/{id:guid}/restore` | Restore operator |  |
| ad | `POST /api/ad/explores/{id:guid}/restore/plan` | Restore operator |  |
| ad | `POST /api/ad/explores/{id:guid}/search` | Restore operator | directory search |
| ad | `GET /api/ad/explores/{id:guid}/tree` | Restore operator | directory tree |
| ad | `GET /api/ad/restore-points/{id:guid}/targets` | Restore operator |  |
| agents | `GET /api/agents` | Read-only |  |
| agents | `POST /api/agents/install` | Administrator |  |
| agents | `GET /api/agents/package` | Administrator | setup package contains the enrollment secret |
| agents | `GET /api/agents/settings` | Administrator | returns the agent enrollment secret |
| agents | `PUT /api/agents/settings` | Administrator |  |
| agents | `POST /api/agents/settings/renew-secret` | Administrator |  |
| agents | `DELETE /api/agents/{id:guid}` | Administrator |  |
| agents | `POST /api/agents/{id:guid}/test` | Operator |  |
| auth | `POST /api/auth/login` | Anonymous |  |
| auth | `POST /api/auth/logout` | Signed-in |  |
| auth | `GET /api/auth/me` | Signed-in |  |
| computers | `GET /api/computers` | Read-only |  |
| computers | `POST /api/computers` | Administrator |  |
| computers | `GET /api/computers/connection` | Read-only |  |
| connections | `GET /api/connections` | Read-only |  |
| connections | `POST /api/connections` | Administrator |  |
| connections | `POST /api/connections/probe` | Administrator |  |
| connections | `GET /api/connections/usage-queries` | Read-only |  |
| connections | `DELETE /api/connections/{id:guid}` | Administrator |  |
| connections | `GET /api/connections/{id:guid}` | Read-only |  |
| connections | `POST /api/connections/{id:guid}/agent` | Administrator |  |
| connections | `GET /api/connections/{id:guid}/inventory` | Read-only |  |
| connections | `PUT /api/connections/{id:guid}/platforms` | Administrator |  |
| connections | `POST /api/connections/{id:guid}/rescan` | Operator |  |
| connections | `DELETE /api/connections/{id:guid}/usage-source` | Administrator |  |
| connections | `PUT /api/connections/{id:guid}/usage-source` | Administrator |  |
| connections | `POST /api/connections/{id:guid}/usage-source/test` | Administrator |  |
| credentials | `GET /api/credentials` | Read-only |  |
| credentials | `POST /api/credentials` | Administrator |  |
| credentials | `GET /api/credentials/linux` | Read-only |  |
| credentials | `POST /api/credentials/linux` | Administrator |  |
| credentials | `DELETE /api/credentials/linux/{id:guid}` | Administrator |  |
| credentials | `GET /api/credentials/sql` | Read-only |  |
| credentials | `POST /api/credentials/sql` | Administrator |  |
| credentials | `DELETE /api/credentials/sql/{id:guid}` | Administrator |  |
| credentials | `DELETE /api/credentials/{id:guid}` | Administrator |  |
| dashboard | `GET /api/dashboard` | Read-only |  |
| file-restore | `GET /api/file-restore/downloads/{token}` | Restore operator | zip of files from a restore point |
| file-restore | `GET /api/file-restore/mounts` | Restore operator |  |
| file-restore | `POST /api/file-restore/mounts` | Restore operator | opens a restore point for browsing |
| file-restore | `DELETE /api/file-restore/mounts/{id:guid}` | Restore operator |  |
| file-restore | `GET /api/file-restore/mounts/{id:guid}` | Restore operator |  |
| file-restore | `POST /api/file-restore/mounts/{id:guid}/downloads` | Restore operator | zip of files from a restore point |
| file-restore | `GET /api/file-restore/mounts/{id:guid}/entries` | Restore operator | file and folder names of a guest |
| file-restore | `GET /api/file-restore/mounts/{id:guid}/file` | Restore operator | file content from a restore point |
| file-restore | `GET /api/file-restore/mounts/{id:guid}/sql` | Restore operator |  |
| file-restore | `POST /api/file-restore/mounts/{id:guid}/sql/downloads` | Restore operator | database files from a restore point |
| file-restore | `POST /api/file-restore/restores` | Restore operator |  |
| home | `GET /api/home` | Signed-in | the caller's own home screen |
| home | `DELETE /api/home/layout` | Signed-in | the caller's own home screen |
| home | `GET /api/home/layout` | Signed-in | the caller's own home screen |
| home | `PUT /api/home/layout` | Signed-in | the caller's own home screen |
| home | `PUT /api/home/layout/default` | Administrator |  |
| instant-recoveries | `GET /api/instant-recoveries` | Read-only |  |
| instant-recoveries | `POST /api/instant-recoveries` | Restore operator |  |
| instant-recoveries | `GET /api/instant-recoveries/host` | Read-only |  |
| instant-recoveries | `GET /api/instant-recoveries/server` | Read-only |  |
| instant-recoveries | `GET /api/instant-recoveries/{sessionId:guid}` | Read-only |  |
| instant-recoveries | `POST /api/instant-recoveries/{sessionId:guid}/migrate` | Restore operator |  |
| instant-recoveries | `POST /api/instant-recoveries/{sessionId:guid}/stop` | Restore operator |  |
| jobs | `GET /api/jobs` | Read-only |  |
| jobs | `POST /api/jobs` | Administrator |  |
| jobs | `DELETE /api/jobs/{id:guid}` | Administrator |  |
| jobs | `GET /api/jobs/{id:guid}` | Read-only |  |
| jobs | `PUT /api/jobs/{id:guid}` | Administrator |  |
| jobs | `POST /api/jobs/{id:guid}/enabled/{enabled:bool}` | Operator |  |
| jobs | `POST /api/jobs/{id:guid}/run` | Operator |  |
| kubernetes | `POST /api/kubernetes/cluster-restores` | Restore operator |  |
| kubernetes | `GET /api/kubernetes/cluster-runs/{sessionId:guid}` | Read-only |  |
| kubernetes | `GET /api/kubernetes/mover` | Read-only |  |
| kubernetes | `PUT /api/kubernetes/mover` | Administrator |  |
| kubernetes | `POST /api/kubernetes/mover/push` | Administrator |  |
| kubernetes | `GET /api/kubernetes/platforms` | Read-only |  |
| kubernetes | `GET /api/kubernetes/setup.yaml` | Administrator | manifest with the cluster agent token |
| proxies | `GET /api/proxies` | Read-only |  |
| proxies | `POST /api/proxies` | Administrator |  |
| proxies | `GET /api/proxies/package` | Administrator |  |
| proxies | `GET /api/proxies/package/{name}` | Administrator |  |
| proxies | `DELETE /api/proxies/{id:guid}` | Administrator |  |
| proxies | `POST /api/proxies/{id:guid}/renew` | Administrator |  |
| repositories | `GET /api/repositories` | Read-only |  |
| repositories | `POST /api/repositories` | Administrator |  |
| repositories | `DELETE /api/repositories/{id:guid}` | Administrator |  |
| repositories | `GET /api/repositories/{id:guid}/chains` | Read-only |  |
| repositories | `DELETE /api/repositories/{id:guid}/evacuate` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/evacuate` | Administrator |  |
| repositories | `PUT /api/repositories/{id:guid}/extent` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/extents` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/gc` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/moves` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/packs` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/rebalance/plan` | Administrator |  |
| repositories | `POST /api/repositories/{id:guid}/rescan` | Operator |  |
| repositories | `PUT /api/repositories/{id:guid}/settings` | Administrator |  |
| restore-points | `GET /api/restore-points` | Read-only |  |
| restore-points | `GET /api/restore-points/vms` | Read-only |  |
| restore-points | `DELETE /api/restore-points/{id:guid}` | Administrator |  |
| restore-points | `GET /api/restore-points/{id:guid}` | Read-only |  |
| restore-points | `GET /api/restore-points/{id:guid}/kubernetes` | Read-only |  |
| restore-points | `GET /api/restore-points/{id:guid}/kubernetes/compare` | Restore operator | backed-up vs live objects, Secrets included |
| restore-points | `GET /api/restore-points/{id:guid}/kubernetes/object` | Restore operator | object as backed up, Secrets included |
| restore-points | `POST /api/restore-points/{id:guid}/kubernetes/restore-plan` | Restore operator |  |
| restore-points | `POST /api/restore-points/{id:guid}/verify` | Operator |  |
| restores | `POST /api/restores` | Restore operator |  |
| sessions | `GET /api/sessions` | Read-only |  |
| sessions | `GET /api/sessions/{id:guid}` | Read-only |  |
| sessions | `GET /api/sessions/{id:guid}/log` | Read-only |  |
| sessions | `POST /api/sessions/{id:guid}/stop` | Restore operator | the handler lets a Restore operator stop only restore kinds (section 1); Operator any |
| sessions | `GET /api/sessions/{id:guid}/throughput` | Read-only |  |
| setup | `POST /api/setup` | Anonymous |  |
| setup | `GET /api/setup/status` | Anonymous |  |
| sql | `GET /api/sql/backup-days/{sessionId:guid}` | Read-only |  |
| sql | `GET /api/sql/backup-runs/{id:guid}/lines` | Read-only |  |
| sql | `GET /api/sql/backup-sets/downloads/{token}` | Restore operator | downloads database backups |
| sql | `POST /api/sql/backup-sets/{id:guid}/link` | Restore operator | download link for a backup set |
| sql | `GET /api/sql/databases` | Read-only |  |
| sql | `GET /api/sql/databases/{id:guid}` | Read-only |  |
| sql | `GET /api/sql/databases/{id:guid}/plan` | Read-only |  |
| sql | `POST /api/sql/exports` | Restore operator | database backup files out of the repository |
| sql | `GET /api/sql/exports/downloads/{token}` | Restore operator | downloads database backups |
| sql | `GET /api/sql/exports/{sessionId:guid}` | Restore operator |  |
| sql | `POST /api/sql/exports/{sessionId:guid}/link` | Restore operator | download link for exported backups |
| sql | `POST /api/sql/inventory` | Restore operator | the restore and publish dialogs' *Connect*; a SQL publisher too, for the VMs of its groups (spec 2026-11-23-1344) |
| sql | `POST /api/sql/publishes` | Restore operator |  |
| sql | `POST /api/sql/restores` | Restore operator |  |
| sql | `GET /api/sql/schedules` | Read-only |  |
| ssh-host-keys | `GET /api/ssh-host-keys` | Read-only |  |
| ssh-host-keys | `DELETE /api/ssh-host-keys/{id:guid}` | Administrator |  |
| storage-systems | `GET /api/storage-systems` | Read-only |  |
| storage-systems | `POST /api/storage-systems` | Administrator |  |
| storage-systems | `POST /api/storage-systems/probe` | Administrator |  |
| storage-systems | `DELETE /api/storage-systems/{id:guid}` | Administrator |  |
| storage-systems | `PUT /api/storage-systems/{id:guid}` | Administrator |  |
| storage-systems | `GET /api/storage-systems/{id:guid}/leftovers` | Read-only |  |
| storage-systems | `PUT /api/storage-systems/{id:guid}/options` | Administrator |  |
| storage-systems | `GET /api/storage-systems/{id:guid}/proxy-access` | Read-only |  |
| storage-systems | `POST /api/storage-systems/{id:guid}/proxy-access/hosts` | Administrator |  |
| storage-systems | `POST /api/storage-systems/{id:guid}/proxy-access/plan` | Administrator |  |
| storage-systems | `POST /api/storage-systems/{id:guid}/readers/{reader}/reset` | Administrator |  |
| storage-systems | `POST /api/storage-systems/{id:guid}/test` | Operator |  |
| storage-systems | `GET /api/storage-systems/{id:guid}/volumes` | Read-only |  |
| storage-systems | `POST /api/storage-systems/{id:guid}/volumes/refresh` | Operator |  |
| storage-systems | `PUT /api/storage-systems/{id:guid}/volumes/{volumeId:guid}` | Administrator |  |
| tape | `GET /api/tape/agents` | Read-only |  |
| tape | `POST /api/tape/agents` | Administrator |  |
| tape | `DELETE /api/tape/agents/{id:guid}` | Administrator |  |
| tape | `POST /api/tape/agents/{id:guid}/token` | Administrator | new tape agent token |
| tape | `GET /api/tape/copies` | Read-only |  |
| tape | `POST /api/tape/copies/{id:guid}/restore` | Restore operator |  |
| tape | `GET /api/tape/copies/{id:guid}/restore-point` | Read-only |  |
| tape | `POST /api/tape/copies/{id:guid}/restore-vm` | Restore operator |  |
| tape | `GET /api/tape/hosts` | Read-only |  |
| tape | `POST /api/tape/hosts/{host}/scan` | Operator |  |
| tape | `GET /api/tape/jobs` | Read-only |  |
| tape | `POST /api/tape/jobs` | Administrator |  |
| tape | `DELETE /api/tape/jobs/{id:guid}` | Administrator |  |
| tape | `PUT /api/tape/jobs/{id:guid}` | Administrator |  |
| tape | `POST /api/tape/jobs/{id:guid}/run` | Operator |  |
| tape | `GET /api/tape/keys` | Read-only |  |
| tape | `POST /api/tape/keys` | Administrator |  |
| tape | `DELETE /api/tape/keys/{id:guid}` | Administrator |  |
| tape | `POST /api/tape/keys/{id:guid}/file` | Administrator |  |
| tape | `GET /api/tape/libraries` | Read-only |  |
| tape | `POST /api/tape/libraries` | Administrator |  |
| tape | `DELETE /api/tape/libraries/{id:guid}` | Administrator |  |
| tape | `GET /api/tape/libraries/{id:guid}` | Read-only |  |
| tape | `PUT /api/tape/libraries/{id:guid}` | Administrator |  |
| tape | `POST /api/tape/libraries/{id:guid}/actions` | Operator |  |
| tape | `GET /api/tape/libraries/{id:guid}/elements` | Read-only |  |
| tape | `POST /api/tape/libraries/{id:guid}/inventory` | Operator |  |
| tape | `GET /api/tape/media` | Read-only |  |
| tape | `POST /api/tape/media/{id:guid}/state` | Operator |  |
| tape | `GET /api/tape/pools` | Read-only |  |
| tape | `POST /api/tape/pools` | Administrator |  |
| tape | `DELETE /api/tape/pools/{id:guid}` | Administrator |  |
| tape | `PUT /api/tape/pools/{id:guid}` | Administrator |  |
| tape | `POST /api/tape/pools/{id:guid}/new-set` | Operator |  |
| tape | `GET /api/tape/requests` | Read-only |  |
| tape | `GET /api/tape/sets` | Read-only |  |
| tokens | `GET /api/tokens` | Signed-in | the caller's own tokens |
| tokens | `POST /api/tokens` | Signed-in | the caller's own tokens |
| tokens | `DELETE /api/tokens/{tokenId:guid}` | Signed-in | the caller's own tokens |
New endpoints of this spec: `/api/users*`, `/api/sign-in-sources*` (Administrator), `/api/audit*` (Administrator; see the open question on Read-only), `/api/auth/password` (any signed-in local user), `/api/auth/oidc/*` (anonymous: challenge and callback).

## 3. Users and sign-in

Order of building: local users and roles first, Active Directory second, OIDC third.

### 3.1 Local users
- **Users & Roles** page and `/api/users`: list (user name, display name, source local | directory | oidc, role, last sign-in, locked), create a local user (password rules as today: 12 characters), set the role, reset the password, lock and unlock, delete.
- **The last local Administrator** cannot be deleted, locked or demoted. A local Administrator is the way in when the directory or the identity provider is down (break-glass).
- **Lost all administrators:** `backdafuckup reset-admin <name>` on the server host (file system access, like the setup token) creates or resets a local Administrator and logs it in the audit log.
- Own password: `POST /api/auth/password` (current and new password; local users only).
- `AppUser` gets `Source` (local | ad | oidc), `LastSignInUtc`, `ExternalId` (AD objectGUID or OIDC `iss`+`sub`); external accounts have no password hash and are created at their first sign-in (Identity external logins, `AspNetUserLogins`).

### 3.2 Active Directory over LDAPS
- **Settings** (*Administration → Settings*, a page of its own since 2026-11-24 so that *Users & Roles* is for permissions only; stored in the catalog, not in appsettings): domain (`corp.example`), domain controllers (host names, port 636; or 389 with StartTLS), base DN, the four group DNs (one per role), optional lookup account (a Windows credential from *Credentials*). A *Test* button binds, shows the DC's certificate (SPKI SHA-256, issuer, expiry) and resolves the four groups.
- **TLS:** LDAPS or StartTLS only; never a plain bind. The DC certificate is checked against the host's trust store, or against the pinned SPKI SHA-256 when the trust store does not know the issuer (`LdapSessionOptions.VerifyServerCertificate` compares the pin; it never returns true without a check). On Linux `System.DirectoryServices.Protocols` uses OpenLDAP's `libldap`, which the server's Linux packages then depend on.
- **Sign-in:** the user name as `user@corp.example`, `CORP\user` or `user` (default domain) → simple bind as the user over the encrypted channel (this checks the password; nothing is stored) → read the user (`objectGUID`, `displayName`, `userAccountControl`) → the role from one search of the mapped groups the user is in, nested included:
  `(&(objectClass=group)(member:1.2.840.113556.1.4.1941:=<user DN>)(|(distinguishedName=<g1>)…(distinguishedName=<g4>)))` (LDAP_MATCHING_RULE_IN_CHAIN). Highest mapped role wins; none → sign-in refused ("not in any backdafuckup group"). A disabled account (`userAccountControl` bit 2) is refused.
- **Group changes:** re-evaluated at every sign-in. With a lookup account the server also re-checks directory users every 15 minutes (disabled, group membership): the stored role is updated, a user without a role loses access at once (the cookie's security stamp changes, its tokens stop working). Without a lookup account directory users cannot create API tokens, and their console cookie lives at most its 12 hours.
- **Several DCs:** tried in order, 5 s connect timeout each; the error names each DC and why.
- **Failed sign-ins:** AD's own lockout applies; the server rate-limits `/api/auth/login` per address and per user name (ASP.NET Core rate limiter) and audits every failure.

### 3.3 OIDC (Entra ID, Keycloak)
- `Microsoft.AspNetCore.Authentication.OpenIdConnect` (part of ASP.NET Core, MIT): authorization code flow with PKCE (`UsePkce`, `ResponseType = code`), scopes `openid profile email`, client secret (stored protected like credentials) or certificate; callback `/signin-oidc`. The console (WebAssembly) starts it with a link to `/api/auth/oidc/start`; after the callback the user gets the console cookie as any other user.
- **Role mapping:** a configurable claim (`roles` or `groups`) and four values (one per role). Entra ID: app roles assigned to groups (claim `roles`) are recommended, since the `groups` claim is left out above 200 groups (overage: `_claim_names`) and would need Microsoft Graph, which is not planned. Keycloak: a group membership mapper (claim `groups`, full path off) or realm/client roles.
- Discovery document and keys over HTTPS with the host's trust store (optional pin). Role re-evaluated at each sign-in; a token of an OIDC user acts with the role of the last sign-in and stops working after `Auth:ExternalTokenIdleDays` (default 30) without a sign-in.
- MFA is the identity provider's (and AD's, through it); the server adds none.

### 3.4 Active Directory as built (2026-11-23)
- **Own LDAP client** (`Server/Ldap/LdapClient.cs`, BER through System.Formats.Asn1, TLS through SslStream): System.DirectoryServices.Protocols cannot check a certificate itself on Linux (setting `VerifyServerCertificate` throws there), so pinning would have worked on Windows only and the Linux packages would have needed libldap. Only simple bind, search (and/or/equality/present/extensible match), StartTLS and unbind; references are not followed.
- **Sign-in** in `POST /api/auth/login`: a name that is no local or provider user's goes to the directory when it is on (`DirectorySignIn`). Roles on object groups from directory groups (F4 for AD, source `ad`), synced like the provider's.
- **Re-check** (`DirectoryRecheck`, 15 min) with the lookup account; directory users without one get no API tokens and a 12-hour cookie without renewal.
- **Limits:** `LoginThrottle` (10 failures per user name in 15 min) and the rate limiter policy `login` per address.

## 4. Audit log

- **Table `audit_events`:** `Id` (v7), `TimeUtc`, `UserId?`, `UserName` (kept after the user is deleted), `Role`, `Via` (console | token `bdfu_xxxxxxxx` prefix | system | cli), `Action` (dotted code, e.g. `auth.sign-in`, `job.update`, `restore.start`), `TargetType`, `TargetId`, `TargetName`, `Result` (succeeded | failed | denied), `Detail` (jsonb: what changed, never a secret), `RemoteAddress`, `SessionId?` (the session an action started). Indexes on `TimeUtc`, (`UserName`, `TimeUtc`), (`Action`, `TimeUtc`).
- **Writing:** `IAuditLog.Record(…)` queues the event; a background writer stores batches (like `SessionEventWriter`) and logs each event with `ILogger` category `Backdafuckup.Audit`, `EventId 9000 "Audit"`, every field as a structured property. Serilog sends that category also to a JSON-lines file `logs/audit-.json` (`Serilog.Formatting.Compact`, Apache-2.0) next to the console sink, so a log collector ships one JSON object per event to Loki with labels `app="backdafuckup"`, `stream="audit"`.
- **Endpoints declare what they audit:** endpoint metadata `.WithAudit("job.update", target: route value "id")` and an endpoint filter records result and status; handlers add the target name and details where only they know them. 403s of signed-in users are recorded as `denied` by the authorization result handler.
- **What is audited:** sign-in (success, failure with the reason but no password, lockout), sign-out, password changes; token created, deleted, first use per token and hour (not every request); users, roles, sign-in sources; every change to jobs, connections, repositories (also extents, moves, evacuations), credentials (names only), proxies, agents and their settings (also the enrollment secret renewal and push installs), storage systems, tape setup and media states, the shared home layout; job runs, session stops, restore point deletion and verification; every restore (VM, namespace, cluster, computer, SQL restore, publish and export, AD restore, file restore, tape restore), instant recovery start, migrate and stop, file-restore mounts opened, file and database downloads (count and size), Kubernetes object views; `reset-admin` on the host.
- **Retention:** `Audit:RetentionDays` (default 365), pruned in `JobScheduler.TickAsync`. No endpoint changes or deletes an event.
- **Console:** *Administration → Audit Log*: time range, user, action group, result, free text; newest first, paged; CSV export of the filtered view; a row opens its details.

## 5. Console

- `AuthState` gets `Role` and `Can(Role minimum)`; a `<RoleGate Min="Operator">` component disables an action (with the tooltip "Needs the Operator role") or hides it where a page is useless without it.
- Navigation: *Users & Roles* and *Audit Log* in *Administration* for Administrators; pages a role cannot use at all are hidden from the menu (e.g. *Credentials* for Read-only), the rest stay visible read-only.
- Buttons for runs, restores, edits and deletes follow the role (job list, job editor, restore wizards, file browser, SQL and AD pages, instant recovery, tape, infrastructure pages).
- A 403 from the API shows the server's text ("Your role … needs …") in the snackbar; no retry.
- The app bar shows the user's role next to the name.
- Sign-in page: user name and password (local or directory), and "Sign in with <provider>" when OIDC is configured.

## 6. Phases and tasks

1. **Save this spec** and the roadmap note.
2. **Phase A — roles and policies** (2026-11-23: built. Deviation: the endpoints do not each call `RequireAuthorization`; `Security/EndpointRoles.cs` holds the inventory of section 2 as one table (method + route pattern → policy), and `RoleEndpointDataSource` wraps every endpoint data source after mapping and adds the policy. The enumeration test fails for an endpoint without a role and for a table entry without an endpoint. The session stop is Restore operator in the table, as section 1 says. The static assets' 404 fallback `{**path:file}` is anonymous. Console: `UserRoles` in Contracts, `AuthState.Role`/`Can`, `RoleGate`, the role in the app bar, actions gated on jobs, sessions, restore menus, instant recovery, infrastructure headers): role constants and policies, roles created at startup, current users stay Administrators, every endpoint group annotated per section 2, fallback `Administer`, the endpoint enumeration test, 403 problem details, the session-stop kind check, the SignalR policy, `AuthState.Role`, `RoleGate`, buttons by role. Tests: a role × endpoint matrix (one representative per area and role: allowed, 403), a Read-only token cannot run a job, the metrics token unchanged, Restore operator stops a restore but not a backup.
3. **Phase B — users** (2026-11-23: built: `Security/UserEndpoints.cs` with list, create, role, password reset (also ends a lockout), lock, unlock, delete (not yourself; with the user's tokens), the last-local-administrator guard, `/api/auth/password`; `AppUser.Source`/`ExternalId`/`LastSignInUtc` (migration `UserSourceAndSignIn`, existing users `local`); `reset-admin` after the migration in `Program.cs`; security stamp checked every minute; console pages *Users & Roles* and *Your account*): `/api/users`, *Users & Roles* page, last-administrator guard, own password, `reset-admin`, `LastSignInUtc`. Tests.
4. **Phase C — audit** (2026-11-23: built. Deviation like phase A: no per-endpoint `.WithAudit`; `AuditMiddleware` records every authenticated non-GET request and the sensitive GETs (downloads, file content, AD and Kubernetes objects, secrets) with an action code derived from the route (`AuditActions`: literals joined, then create/update/delete/read or the named action) and the first route parameter as target; handlers add a name, detail or session through `Audit.Target/Detail/Session`. Refusals in `RoleForbiddenResultHandler`, sign-in, setup, token use and `reset-admin` record themselves. `AuditLog` stores batches in `audit_events` (migration `AuditEvents`), logs each event under `Backdafuckup.Audit` (9000) into `logs/audit-*.json` (`RenderedCompactJsonFormatter`), prunes after `Audit:RetentionDays`. `GET /api/audit`, `GET /api/audit/export.csv`, console page *Audit Log*): `audit_events` and migration, `IAuditLog` and writer, endpoint metadata on every changing endpoint, sign-in events, JSON sink, console page, retention. Tests: one event per audited action family; no secret in `Detail` (scan for credential values in a test that creates credentials); denied requests recorded.
5. **Phase D — Active Directory:** sign-in sources settings and test, LDAPS/StartTLS with pinning, bind and group lookup behind `IDirectoryClient` (a fake for tests), external user rows, the re-check with a lookup account, rate limiting. Live test against the lab forest (runbook).
6. **Phase E — OIDC** (2026-11-23: built ahead of D, the user's wish: settings in the catalog (`auth.oidc`, secret protected) through `OidcSettingsStore`, handler options rebuilt after a change (`ConfigureOidcOptions`, options cache cleared); `OidcSignIn.SignInAsync` maps the claim to the role (highest wins, none or Entra group overage refused), finds the user by issuer+subject or creates it (source oidc; a name taken by another account refuses), sets the role, and replaces the principal with the Identity one, so the console cookie is issued; failures go back to `/?signin-error=`. `/api/auth/sources`, `/api/auth/oidc/start`, `/api/sign-in-sources/oidc` (GET, PUT, test). Integration test against Keycloak 26.0.7 in a container, the browser played by the test (form_post). Console: the button on the sign-in page, the settings on Users & Roles): settings, challenge and callback, claim mapping, idle limit for tokens; integration test against a Keycloak container (Apache-2.0); Entra ID live test when an app registration is available.

Each phase: tests green, admin guide (new section *Users, roles and audit*) and lab runbook updated, commit and deploy.

## 7. Risks

| Risk | Meaning | Mitigation |
|---|---|---|
| Deny by default | An endpoint left without a policy becomes admin-only | The enumeration test lists them; the matrix test covers each area. |
| Locking everybody out | Directory down, last admin demoted | Last-local-admin guard; `reset-admin` on the host. |
| Scripts break | Tokens of users who lose rights | Existing users stay Administrators; 403 texts name the needed role. |
| Group overage (Entra ID) | No groups in the token | App roles recommended; documented. |
| `libldap` on Linux | Missing native library | Package dependency; error names it. |
| Audit volume | Token use on every request | First use per token and hour only. |

## 8. Tests
- **Unit:** role hierarchy and policy mapping; group-to-role resolution (highest wins, none refused, disabled refused); claim mapping for Entra ID and Keycloak shapes; audit event building (no secrets); rate limiter settings.
- **Integration (Server.Tests):** the endpoint enumeration test; the role matrix with cookie users and tokens of each role; session stop by kind; `/api/users` guards; audit events for sign-in, a job change, a restore, a download, a denied call; OIDC against Keycloak in a container; AD through the fake `IDirectoryClient`.
- **Console (Web.Tests):** `RoleGate` disables and explains; navigation by role; users page.
- **Lab runbook:** AD sign-in with users in each group (nested group included), a disabled account, a user removed from the group losing access within 15 minutes, LDAPS with a pinned certificate; OIDC with Keycloak (and Entra ID if available); audit events visible in Loki.

## 9. Docs
- `docs/admin-guide.md`: section *Users, roles and audit* (roles table, which page needs which role, local users and break-glass, AD settings and groups, OIDC settings for Entra ID and Keycloak, the audit log, Loki labels, `reset-admin`).
- `agent-os/product/roadmap.md`: the item points to this spec.
