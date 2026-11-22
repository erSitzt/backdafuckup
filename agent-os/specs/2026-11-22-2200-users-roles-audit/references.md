# References for Users, Roles and Audit

## In this repository

### Authentication and authorization today
- **Setup and sign-in:** `src/Backdafuckup.Server/Api/AuthEndpoints.cs` (`SetupTokenService`, `/api/setup`, `/api/auth/login|logout|me`, role `Administrator`).
- **Policies and schemes:** `src/Backdafuckup.Server/Program.cs` (`AddAuthentication(ApiTokens.SelectorScheme)`, `AddIdentityCookies`, `ConfigureApplicationCookie`, `AddIdentityCore<AppUser>().AddRoles<IdentityRole<Guid>>()`, default and fallback policy `fullAccess`, `MetricsEndpoint.Policy`, the endpoint map order).
- **API tokens:** `src/Backdafuckup.Server/Api/ApiTokens.cs` (`ApiTokenAuthenticationHandler`: role claims from the user, `TokenClaim`, `ScopeClaim`, `IsTokenRequest`, `IsMetricsToken`, 403 text for metrics tokens), `ApiTokenEntity` in `Data/Entities.cs`.
- **Catalog:** `src/Backdafuckup.Server/Data/AppDbContext.cs` (`IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>`), `AppUser` in `Data/Entities.cs`.
- **CSRF:** `CsrfHeaderMiddleware` in `src/Backdafuckup.Server/Api/OperationEndpoints.cs`.
- **Inline role check:** `src/Backdafuckup.Server/Api/HomeEndpoints.cs` (`CurrentAsync`, shared layout for administrators).
- **SignalR:** `LiveHub`, `SignalRLiveNotifier` in `Api/OperationEndpoints.cs`, mapped at `/hubs/live`.

### Endpoints (inventory source)
- `src/Backdafuckup.Server/Api/*Endpoints.cs`, `Agents/AgentEndpoints.cs`, `Computers/ComputerEndpoints.cs`, `Computers/MachineBackupEndpoints.cs`, `Movers/MoverEndpoints.cs`, `Clusters/ClusterAgentEndpoints.cs`, `Clusters/KubernetesUsageSources.cs`.
- Machine authentication: `Agents/AgentService.cs` (`AuthenticateAsync`, agent key header), `Proxies/ProxyAgents.cs`, tape agents in `Api/TapeEndpoints.cs` (`MapTapeAgentEndpoints`).
- Per-user state: `FileRestore/FileRestoreMounts.cs` (`ForUser`), `FileRestore/FileRestoreDownloads`, `SessionEntity.TriggeredBy`.

### Reusable pieces
- **LDAP:** `System.DirectoryServices.Protocols` (in `Directory.Packages.props`); `src/Backdafuckup.Agent/WindowsAdEnvironment.cs` (`LdapConnection`, signing and sealing).
- **Certificate pins:** `PinnedCertificate` in `src/Backdafuckup.Core/Hypervisor/Model.cs`, the probe flow of connections (`/api/connections/probe`).
- **Protected secrets:** `CredentialProtector` (credentials, used by connections and the Kubernetes setup).
- **Background writer:** `SessionEventWriter` in `src/Backdafuckup.Server/Engine/EngineInfrastructure.cs` (batched writes, the pattern for the audit writer).
- **Housekeeping:** `JobScheduler.TickAsync` in `src/Backdafuckup.Server/Engine/EngineServices.cs` (session history purge).
- **Console:** `src/Backdafuckup.Web/Services/AuthState.cs`, `Services/ApiClient.cs` (401 event, `ApiException`), `Layout/MainLayout.razor` (app bar with the user), `Layout/NavMenu.razor` (*Administration* group), `Pages/ApiTokens.razor`.

## Public documentation
- ASP.NET Core: authorization policies and `RequireRole`, `IAuthorizationMiddlewareResultHandler`, endpoint metadata and filters, the rate limiting middleware, Identity external logins (`AspNetUserLogins`), security stamps.
- ASP.NET Core OpenID Connect handler (`Microsoft.AspNetCore.Authentication.OpenIdConnect`): authorization code flow, `UsePkce`, claim actions.
- OpenID Connect Core 1.0; RFC 6749 (OAuth 2.0), RFC 7636 (PKCE).
- Microsoft Entra ID: app roles in the `roles` claim, the `groups` claim and group overage (`_claim_names`).
- Keycloak: group membership mapper, realm and client roles.
- LDAP: RFC 4511 (protocol), RFC 4513 (authentication methods, StartTLS), RFC 4515 (filters).
- Active Directory (MS-ADTS): `LDAP_MATCHING_RULE_IN_CHAIN` (1.2.840.113556.1.4.1941), `userAccountControl` flags, `objectGUID`, `userPrincipalName`.
- `System.DirectoryServices.Protocols`: `LdapConnection`, `LdapSessionOptions.SecureSocketLayer`, `StartTransportLayerSecurity`, `VerifyServerCertificate`; on Linux it uses OpenLDAP's `libldap`.
- Serilog: `Serilog.Formatting.Compact` (JSON lines); Grafana Loki labels and JSON parsing (`| json`).
