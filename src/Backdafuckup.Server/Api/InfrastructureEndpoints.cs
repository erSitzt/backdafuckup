using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Security;
using Backdafuckup.Storage;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

public static class InfrastructureEndpoints
{
    public static void MapInfrastructureEndpoints(this IEndpointRouteBuilder app)
    {
        var connections = app.MapGroup("/api/connections");
        Clusters.KubernetesUsageSources.Map(connections);
        Proxies.ManagedProxyEndpoints.Map(connections, app);

        connections.MapGet("/", async (AppDbContext db, Clusters.ClusterAgents agents, string? kind, HttpContext http, CancellationToken ct) =>
        {
            var query = db.Connections.Include(c => c.Credential).Include(c => c.Hosts).AsQueryable();

            // Roles on object groups: the pools and vCenters of the groups' VMs (restore targets).
            if (await ScopeQueries.ConnectionsAsync(db, await http.ScopeAsync(), ct) is { } mine)
            {
                var ids = mine.ToList();
                query = query.Where(c => ids.Contains(c.Id));
            }

            if (!ConnectionKinds.TryParseList(kind, out var kinds, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            if (kinds is not null)
            {
                var wanted = kinds.ToList();
                query = query.Where(c => wanted.Contains(c.Kind));
            }
            else
            {
                // The computers' built-in connection is no platform to manage: listed only when asked for by kind.
                query = query.Where(c => c.Kind != HypervisorKind.Computers);
            }

            return Results.Ok((await query.OrderBy(c => c.DisplayName).ToListAsync(ct)).Select(c => WithAgent(c, agents)));
        }).WithDescription("All connections: pools, Kubernetes clusters and vCenters. kind=XenServer, kind=Kubernetes or kind=VSphere returns those kinds only (several separated by commas, e.g. kind=XenServer,VSphere).");

        connections.MapGet("/{id:guid}", async (Guid id, AppDbContext db, Clusters.ClusterAgents agents, CancellationToken ct) =>
            await db.Connections.Include(c => c.Credential).Include(c => c.Hosts).FirstOrDefaultAsync(c => c.Id == id, ct) is { } c ? Results.Ok(WithAgent(c, agents)) : Results.NotFound());

        connections.MapPost("/probe", async (ProbeRequestDto request, ConnectionManager manager, CancellationToken ct) =>
        {
            if (!ConnectionKinds.TryParse(request.Kind, out var kind))
            {
                return Results.Problem($"Unknown connection kind '{request.Kind}' ({ConnectionKinds.Accepted}).", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Ok((await manager.Provider(kind).ProbeCertificateAsync(request.Address.Trim(), request.Port, ct)).ToDto());
            }
            catch (NotSupportedException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                return Results.Problem($"Cannot connect to {request.Address}:{request.Port}: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        });

        connections.MapPost("/", async (CreateConnectionDto request, AppDbContext db, ConnectionManager manager, CredentialProtector protector, TimeProvider time, HttpContext http, CancellationToken ct) =>
        {
            if (!ConnectionKinds.TryParse(request.Kind, out var kind))
            {
                return Results.Problem($"Unknown connection kind '{request.Kind}' ({ConnectionKinds.Accepted}).", statusCode: StatusCodes.Status400BadRequest);
            }

            var noun = ConnectionKinds.Noun(kind);
            if (await db.Connections.AnyAsync(c => c.DisplayName == request.DisplayName, ct))
            {
                return Results.Problem($"A connection named '{request.DisplayName}' already exists.", statusCode: StatusCodes.Status409Conflict);
            }

            // A cluster behind its agent: nothing to test yet; the setup manifest brings the agent, which then connects.
            if (kind == HypervisorKind.Kubernetes && string.Equals(request.Access, nameof(ConnectionAccess.Agent), StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(request.DisplayName))
                {
                    return Results.Problem("Give the cluster a name.", statusCode: StatusCodes.Status400BadRequest);
                }

                var created = time.GetUtcNow();
                var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var behindAgent = new HypervisorConnection
                {
                    Kind = kind,
                    DisplayName = request.DisplayName.Trim(),
                    Address = Backdafuckup.Core.DataMover.ClusterTunnel.ApiServerName,
                    Port = 443,
                    Access = ConnectionAccess.Agent,
                    Status = ConnectionStatus.Unknown,
                    LastError = "Waiting for the agent: apply the cluster's setup manifest.",
                    Credential = new Credential { Username = "agent", ProtectedSecret = protector.Protect(token), CreatedUtc = created, UpdatedUtc = created },
                };
                db.Connections.Add(behindAgent);
                await db.SaveChangesAsync(ct);
                return Results.Created($"/api/connections/{behindAgent.Id}", behindAgent.ToDto() with { Agent = new ConnectionAgentDto(false, null, null, null, null, null, null) });
            }

            var pins = request.TrustedCertificates.Select(c => new PinnedCertificate(c.HostAddress, c.SpkiSha256, c.Sha256Thumbprint, string.Empty)).ToList();
            if (kind == HypervisorKind.Kubernetes)
            {
                if (CaPin(request.CaCertificatePem) is not { } ca)
                {
                    return Results.Problem("Give the cluster's CA certificate (PEM): the ca.crt of the token secret, e.g. kubectl -n backdafuckup-system get secret backdafuckup-token -o jsonpath='{.data.ca\\.crt}' | base64 -d.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                pins = [ca];
            }

            var settings = new ConnectionSettings(
                Guid.Empty, kind, request.Address.Trim(), request.Port,
                new System.Net.NetworkCredential(request.UserName, request.Password), TlsTrustMode.Pinned,
                pins,
                ConnectionManager.KindOptions(kind, allowInsecureNbd: request.AllowInsecureNbd));
            var result = await manager.Provider(kind).TestConnectionAsync(settings, ct);
            if (result.UntrustedHosts.Count > 0)
            {
                return Results.Json(new UntrustedCertificatesDto(result.Error ?? "Untrusted certificate", result.UntrustedHosts.Select(p => p.ToDto()).ToList()), statusCode: StatusCodes.Status409Conflict);
            }

            if (!result.Success || result.Platform is null)
            {
                return Results.Problem(result.Error ?? "Connection failed.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await db.Connections.AnyAsync(c => c.PlatformId == result.Platform.PlatformId, ct))
            {
                return Results.Problem($"The {noun} '{result.Platform.PlatformName}' ({result.Platform.MasterAddress}) is already registered.", statusCode: StatusCodes.Status409Conflict);
            }

            var now = time.GetUtcNow();
            var user = http.User.Identity?.Name;
            var connection = new HypervisorConnection
            {
                Kind = kind,
                DisplayName = request.DisplayName,
                Address = request.Address.Trim(),
                Port = request.Port,
                CurrentMasterAddress = result.Platform.MasterAddress,
                PlatformId = result.Platform.PlatformId,
                PlatformName = result.Platform.PlatformName,
                ProductName = result.Platform.ProductName,
                ProductVersion = result.Platform.ProductVersion,
                AllowInsecureNbd = kind == HypervisorKind.XenServer && request.AllowInsecureNbd,
                Status = ConnectionStatus.Connected,
                LastConnectedUtc = now,
                Credential = new Credential { Username = request.UserName, ProtectedSecret = protector.Protect(request.Password), CreatedUtc = now, UpdatedUtc = now },
            };

            // Pins: what the user confirmed plus the certificates of all pool hosts reported by the trusted master.
            foreach (var pin in request.TrustedCertificates.Select(c => new PinnedCertificate(c.HostAddress, c.SpkiSha256, c.Sha256Thumbprint, string.Empty))
                         .Concat(result.HostPins).GroupBy(p => p.HostAddress, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()))
            {
                connection.Hosts.Add(new ConnectionHost { Address = pin.HostAddress, SpkiSha256 = pin.SpkiSha256, Sha256Thumbprint = pin.Sha256Thumbprint, CertificatePem = pin.Pem, TrustedUtc = now, TrustedBy = user });
            }

            db.Connections.Add(connection);
            await db.SaveChangesAsync(ct);
            await TryRefreshInventoryAsync(connection.Id, db, manager, time, ct);
            await db.Entry(connection).ReloadAsync(ct);
            return Results.Created($"/api/connections/{connection.Id}", connection.ToDto());
        });

        connections.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            if (await db.Jobs.AnyAsync(j => j.ConnectionId == id, ct))
            {
                return Results.Problem("The connection is still used by backup jobs.", statusCode: StatusCodes.Status409Conflict);
            }

            if (await db.Proxies.Where(p => p.ManagedConnectionId == id).Select(p => p.Name).ToListAsync(ct) is { Count: > 0 } managed)
            {
                return Results.Problem($"The connection still has the managed proxy VMs {string.Join(", ", managed)}; turn managed proxy VMs off for it, " +
                                       "or remove them under Backup Proxies, first.", statusCode: StatusCodes.Status409Conflict);
            }

            var connection = await db.Connections.FindAsync([id], ct);
            if (connection is null)
            {
                return Results.NotFound();
            }

            // The connection first: it refers to its credential, which goes after it.
            await db.Inventory.Where(i => i.ConnectionId == id).ExecuteDeleteAsync(ct);
            db.Connections.Remove(connection);
            await db.SaveChangesAsync(ct);
            await db.Credentials.Where(c => c.Id == connection.CredentialId).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        });

        connections.MapPut("/{id:guid}/account", async (
            Guid id, UpdateConnectionAccountDto request, AppDbContext db, ConnectionManager manager, CredentialProtector protector, TimeProvider time, HttpContext http,
            CancellationToken ct) =>
        {
            var connection = await db.Connections.Include(c => c.Credential).Include(c => c.Hosts).FirstOrDefaultAsync(c => c.Id == id, ct);
            if (connection is null)
            {
                return Results.NotFound();
            }

            var kind = connection.Kind;
            var noun = ConnectionKinds.Noun(kind);
            if (kind == HypervisorKind.Computers)
            {
                return Results.Problem("The computers' connection has no account: each computer's agent signs in on its own.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (string.IsNullOrEmpty(request.Password) || (kind != HypervisorKind.Kubernetes && string.IsNullOrWhiteSpace(request.UserName)))
            {
                return Results.Problem(kind == HypervisorKind.Kubernetes ? "Give the cluster's ServiceAccount token." : "Give the user and its password.", statusCode: StatusCodes.Status400BadRequest);
            }

            // A cluster behind its agent goes back to direct access: its API server, a token and the CA it is signed by.
            var toDirect = kind == HypervisorKind.Kubernetes && connection.Access == ConnectionAccess.Agent;
            if (toDirect && string.IsNullOrWhiteSpace(request.Address))
            {
                return Results.Problem("Give the address of the cluster's API server for direct access.", statusCode: StatusCodes.Status400BadRequest);
            }

            var pins = connection.Hosts.Select(h => new PinnedCertificate(h.Address, h.SpkiSha256, h.Sha256Thumbprint, h.CertificatePem)).ToList();
            if (kind == HypervisorKind.Kubernetes && (toDirect || !string.IsNullOrWhiteSpace(request.CaCertificatePem)))
            {
                if (CaPin(request.CaCertificatePem) is not { } ca)
                {
                    return Results.Problem("Give the cluster's CA certificate (PEM): the ca.crt of the token secret.", statusCode: StatusCodes.Status400BadRequest);
                }

                pins = [ca];
            }

            var address = toDirect ? request.Address!.Trim() : connection.CurrentMasterAddress ?? connection.Address;
            var port = toDirect ? request.Port ?? 6443 : connection.Port;
            var settings = new ConnectionSettings(
                connection.Id, kind, address, port, new System.Net.NetworkCredential(request.UserName.Trim(), request.Password), connection.TrustMode, pins,
                ConnectionManager.Options(connection, ConnectionManager.KindOptions(kind, connection.AllowInsecureNbd)));
            var result = await manager.Provider(kind).TestConnectionAsync(settings, ct);
            if (result.UntrustedHosts.Count > 0)
            {
                return Results.Json(new UntrustedCertificatesDto(result.Error ?? "Untrusted certificate", result.UntrustedHosts.Select(p => p.ToDto()).ToList()), statusCode: StatusCodes.Status409Conflict);
            }

            if (!result.Success || result.Platform is null)
            {
                return Results.Problem(result.Error ?? "Connection failed.", statusCode: StatusCodes.Status400BadRequest);
            }

            // The account may change, the platform may not: its jobs and restore points belong to this one.
            if (connection.PlatformId is { Length: > 0 } platform && result.Platform.PlatformId != platform)
            {
                return Results.Problem(
                    $"This account reaches another {noun} ('{result.Platform.PlatformName}' at {result.Platform.MasterAddress}) than {connection.DisplayName}: a connection keeps its {noun}. Add the other one as a connection of its own.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var now = time.GetUtcNow();
            connection.Credential.Username = request.UserName.Trim();
            connection.Credential.ProtectedSecret = protector.Protect(request.Password);
            connection.Credential.UpdatedUtc = now;
            if (kind == HypervisorKind.Kubernetes && pins.Count > 0 && (toDirect || !string.IsNullOrWhiteSpace(request.CaCertificatePem)))
            {
                connection.Hosts.Clear();
                foreach (var pin in pins.Concat(result.HostPins).GroupBy(p => p.HostAddress, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()))
                {
                    connection.Hosts.Add(new ConnectionHost { Address = pin.HostAddress, SpkiSha256 = pin.SpkiSha256, Sha256Thumbprint = pin.Sha256Thumbprint, CertificatePem = pin.Pem, TrustedUtc = now, TrustedBy = http.User.Identity?.Name });
                }
            }

            if (toDirect)
            {
                connection.Access = ConnectionAccess.Direct;
                connection.Address = address;
                connection.Port = port;
            }

            connection.Status = ConnectionStatus.Connected;
            connection.LastError = null;
            connection.LastConnectedUtc = now;
            await db.SaveChangesAsync(ct);
            await TryRefreshInventoryAsync(connection.Id, db, manager, time, ct);
            await db.Entry(connection).ReloadAsync(ct);
            return Results.Ok(connection.ToDto());
        }).WithDescription(
            "Gives a connection a new account (a changed password, a new ServiceAccount token), tested first: it must reach the same pool, vCenter or cluster. " +
            "A Kubernetes cluster reached through its agent goes back to direct access with Address, Port and CaCertificatePem (the agent can then be removed from the cluster).");

        connections.MapPost("/{id:guid}/agent", async (Guid id, AppDbContext db, CredentialProtector protector, Clusters.ClusterAgents agents, TimeProvider time, CancellationToken ct) =>
        {
            var connection = await db.Connections.Include(c => c.Credential).Include(c => c.Hosts).FirstOrDefaultAsync(c => c.Id == id, ct);
            if (connection is null)
            {
                return Results.NotFound();
            }

            if (connection.Kind != HypervisorKind.Kubernetes)
            {
                return Results.Problem("Only Kubernetes clusters are reached through an agent.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (connection.Access == ConnectionAccess.Agent)
            {
                return Results.Ok(WithAgent(connection, agents));
            }

            // From now on through the agent: its connect token replaces the stored ServiceAccount token and the pins.
            var now = time.GetUtcNow();
            var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            connection.Access = ConnectionAccess.Agent;
            connection.Address = Backdafuckup.Core.DataMover.ClusterTunnel.ApiServerName;
            connection.Port = 443;
            connection.Credential.Username = "agent";
            connection.Credential.ProtectedSecret = protector.Protect(token);
            connection.Credential.UpdatedUtc = now;
            connection.Hosts.Clear();
            connection.Status = ConnectionStatus.Unknown;
            connection.LastError = "Waiting for the agent: apply the cluster's setup manifest with the agent.";
            await db.SaveChangesAsync(ct);
            return Results.Ok(WithAgent(connection, agents));
        }).WithDescription(
            "Reaches a Kubernetes cluster through its agent from now on (jobs and restore points stay): the stored token and pins are replaced by a connect token, " +
            "which the cluster's setup manifest with the agent (GET /api/kubernetes/setup.yaml?connectionId=…) holds. PUT …/account with a token, the API server and its CA goes back to direct access.");

        // The platforms of a cluster set by hand, or (null) detected again; the product name follows at once.
        connections.MapPut("/{id:guid}/platforms", async (Guid id, SetConnectionPlatformsDto request, AppDbContext db, Clusters.ClusterAgents agents, CancellationToken ct) =>
        {
            var connection = await db.Connections.Include(c => c.Credential).Include(c => c.Hosts).FirstOrDefaultAsync(c => c.Id == id, ct);
            if (connection is null)
            {
                return Results.NotFound();
            }

            if (connection.Kind != HypervisorKind.Kubernetes)
            {
                return Results.Problem("Only Kubernetes clusters have platforms.", statusCode: StatusCodes.Status400BadRequest);
            }

            var ids = request.Override?.Select(i => i.Trim()).Where(i => i.Length > 0 && i != "kubernetes").Distinct(StringComparer.Ordinal).ToList();
            if (ids is not null && KubernetesPlatformMapping.Check(ids) is { } problem)
            {
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
            }

            connection.PlatformOverride = ids;
            connection.ProductName = Backdafuckup.Kubernetes.KubernetesPlatformSet.Of(ids ?? connection.DetectedPlatforms?.Select(d => d.Id)).Display;
            await db.SaveChangesAsync(ct);
            return Results.Ok(WithAgent(connection, agents));
        });

        connections.MapPost("/{id:guid}/rescan", async (
            Guid id, AppDbContext db, ConnectionManager manager, TimeProvider time, [Microsoft.AspNetCore.Mvc.FromServices] Movers.MoverRegistry images, ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            if (await TryRefreshInventoryAsync(id, db, manager, time, ct) is { } error)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status502BadGateway);
            }

            await UpdateNodeAgentAsync(id, db, manager, images, loggers.CreateLogger("Backdafuckup.Server.NodeAgents"), ct);
            return Results.NoContent();
        });

        connections.MapGet("/{id:guid}/inventory", async (Guid id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var items = await db.Inventory.Where(i => i.ConnectionId == id).OrderBy(i => i.Kind).ThenBy(i => i.Name).ToListAsync(ct);
            var scope = await http.ScopeAsync();
            if (await ScopeQueries.ConnectionsAsync(db, scope, ct) is { } mine)
            {
                // Roles on object groups: in the pools and vCenters of the groups' VMs, the hosts, storage, networks and
                // folders (restore targets) and the groups' VMs; no other VM, no Kubernetes objects.
                if (!mine.Contains(id))
                {
                    return Results.Ok(Array.Empty<InventoryItemDto>());
                }

                items = [.. items.Where(i => i.Kind is InventoryKind.Host or InventoryKind.Storage or InventoryKind.Network or InventoryKind.Folder or InventoryKind.ResourcePool
                                             || (i.Kind == InventoryKind.Vm && scope.Sees(i.NativeId)))];
            }

            return Results.Ok(items.Select(i => i.ToDto()));
        });

        // A VM's disks as the platform has them now, for the choice of the disks a job leaves out: read live, with the
        // identity a backup uses, so the choice finds them again.
        connections.MapGet("/{id:guid}/vms/{nativeId}/disks", async (Guid id, string nativeId, AppDbContext db, ConnectionManager manager, CancellationToken ct) =>
        {
            var connection = await db.Connections.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.DisplayName, c.Kind }).FirstOrDefaultAsync(ct);
            if (connection is null)
            {
                return Results.NotFound();
            }

            if (!ConnectionKinds.VmPlatforms.Contains(connection.Kind))
            {
                return Results.Problem($"{connection.DisplayName} has no VM disks to choose from: only VMs (XCP-ng, vSphere, Hyper-V) leave disks out.", statusCode: StatusCodes.Status400BadRequest);
            }

            IReadOnlyList<VmDiskInfo>? disks;
            try
            {
                await using var session = await manager.OpenAsync(id, ct);
                if (session is not IVmDiskSource source)
                {
                    return Results.Problem($"{connection.DisplayName} cannot list the disks of a VM.", statusCode: StatusCodes.Status400BadRequest);
                }

                disks = await source.GetVmDisksAsync(nativeId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return Results.Problem($"Reading the disks of VM {nativeId} from {connection.DisplayName} failed: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }

            if (disks is null)
            {
                return Results.Problem($"{connection.DisplayName} has no VM {nativeId} (any more).", statusCode: StatusCodes.Status404NotFound);
            }

            var system = VmDiskSelection.SystemDisk([.. disks.Where(d => d.NotBackedUp is null).Select(d => d.Candidate)]);
            return Results.Ok(disks.Select(d => new VmDiskDto(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, d.Key == system && d.NotBackedUp is null, d.StorageName, d.NotBackedUp)));
        });

        // The platform catalog, for setting a cluster's platforms by hand.
        app.MapGet("/api/kubernetes/platforms", () => Backdafuckup.Kubernetes.KubernetesPlatformCatalog.Builtin.Profiles.Where(p => !p.Always).Select(KubernetesPlatformMapping.ToDto));

        app.MapGet("/api/kubernetes/setup.yaml", async (
                bool? restore, bool? download, Guid? connectionId, bool? nodeAgent, AppDbContext db, CredentialProtector protector, Agents.AgentSettingsStore settings,
                [Microsoft.AspNetCore.Mvc.FromServices] Movers.MoverRegistry images, CancellationToken ct) =>
            {
                Backdafuckup.Kubernetes.ClusterAgentManifest? agent = null;
                Backdafuckup.Kubernetes.NodeAgentManifest? node = null;
                HypervisorConnection? cluster = null;
                if (connectionId is { } id)
                {
                    var connection = cluster = await db.Connections.AsNoTracking().Include(c => c.Credential).FirstOrDefaultAsync(c => c.Id == id && c.Kind == HypervisorKind.Kubernetes, ct);
                    if (connection is null)
                    {
                        return Results.NotFound();
                    }

                    if (connection.Access == ConnectionAccess.Agent)
                    {
                        var url = await settings.GetServerUrlAsync(ct);
                        if (string.IsNullOrWhiteSpace(url))
                        {
                            return Results.Problem("Set the address under which the cluster reaches this server first (Guest agents → Settings → server address).", statusCode: StatusCodes.Status409Conflict);
                        }

                        Backdafuckup.Core.DataMover.MoverDeployment mover;
                        try
                        {
                            mover = await images.EnsurePushedAsync(null, ct);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or Movers.RegistryException or HttpRequestException)
                        {
                            return Results.Problem($"The agent runs the mover image, which is not in a registry the cluster can pull from yet (Kubernetes Clusters → Mover image): {ex.Message}",
                                statusCode: StatusCodes.Status409Conflict);
                        }

                        agent = new Backdafuckup.Kubernetes.ClusterAgentManifest(
                            connection.Id, url.TrimEnd('/') + "/", settings.ServerPins(), protector.Unprotect(connection.Credential.ProtectedSecret), mover.Image, mover.PullSecretName, mover.DockerConfigJson);
                    }
                }

                // The node agent: its kubelet directory from the cluster's platforms (the base's without a cluster).
                if (nodeAgent == true)
                {
                    var url = await settings.GetServerUrlAsync(ct);
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return Results.Problem("Set the address under which the cluster reaches this server first (Guest agents → Settings → server address): the node agents send the files they read there.",
                            statusCode: StatusCodes.Status409Conflict);
                    }

                    Backdafuckup.Core.DataMover.MoverDeployment mover;
                    try
                    {
                        mover = await images.EnsurePushedAsync(null, ct);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Movers.RegistryException or HttpRequestException)
                    {
                        return Results.Problem($"The node agent runs the mover image, which is not in a registry the cluster can pull from yet (Kubernetes Clusters → Mover image): {ex.Message}",
                            statusCode: StatusCodes.Status409Conflict);
                    }

                    var platforms = Backdafuckup.Kubernetes.KubernetesPlatformSet.Of(cluster?.PlatformOverride ?? cluster?.DetectedPlatforms?.Select(d => d.Id));
                    node = new Backdafuckup.Kubernetes.NodeAgentManifest(url.TrimEnd('/') + "/", settings.ServerPins(), mover.Image, platforms.KubeletRootDir, mover.PullSecretName, mover.DockerConfigJson);
                }

                var manifest = Backdafuckup.Kubernetes.KubernetesSetup.Manifest(restore != false, agent, node);
                return download == true
                    ? Results.File(System.Text.Encoding.UTF8.GetBytes(manifest), "application/yaml", Backdafuckup.Kubernetes.KubernetesSetup.FileName)
                    : Results.Text(manifest, "application/yaml");
            })
            .WithDescription(
                "The objects a Kubernetes cluster needs for backdafuckup: work namespace, ServiceAccount with a token, backup and (unless restore=false) restore roles. " +
                "With connectionId of a cluster reached through its agent also the agent (Deployment, connect token, pull secret); the mover image is pushed first if needed. " +
                "nodeAgent=true adds the node agent (a DaemonSet in backdafuckup-node that reads pod volumes and the kubelets' usage numbers; its kubelet directory from the cluster's platforms). " +
                "download=true returns it as a file.");

        var repositories = app.MapGroup("/api/repositories");

        repositories.MapGet("/", async (AppDbContext db, RepositoryManager manager, ScaleOut.IVolumeSpace volumes, CancellationToken ct) => await ListRepositoriesAsync(db, manager, volumes, ct));

        repositories.MapPost("/", async (CreateRepositoryDto request, AppDbContext db, TimeProvider time, Sql.SqlCatalogBackfill backfill, Proxies.ProxyAgents proxies,
            RepositoryManager manager, ObjectStoreRepositories objectStores, CredentialProtector protector, RepositoryKeys keys, CancellationToken ct) =>
        {
            if (await db.Repositories.AnyAsync(r => r.Name == request.Name, ct))
            {
                return Results.Problem($"A repository named '{request.Name}' already exists.", statusCode: StatusCodes.Status409Conflict);
            }

            if (request.PackSizeMiB is < 16 or > 512)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(CreateRepositoryDto.PackSizeMiB)] = ["The pack size must be between 16 and 512 MiB."] });
            }

            if (request.EncryptionKeyId is { } chosenKey && !await db.TapeKeys.AnyAsync(k => k.Id == chosenKey, ct))
            {
                return Results.Problem($"The key {chosenKey} is not in the key list (Settings → Keys).", statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.ObjectStore is { } objectStore)
            {
                return request.HostProxyId is { } holder
                    ? await CreateOnProxyObjectStoreAsync(request, objectStore, holder, db, proxies, protector, manager, keys, time, backfill, ct)
                    : await CreateOnObjectStoreAsync(request, objectStore, db, objectStores, protector, manager, keys, time, backfill, ct);
            }

            if (request.HostProxyId is { } proxyId)
            {
                return await CreateOnProxyAsync(request, proxyId, db, proxies, manager, keys, time, backfill, ct);
            }

            var path = Path.GetFullPath(request.Path.Trim());
            var import = File.Exists(Path.Combine(path, LocalDirectoryRepository.DescriptorFileName));
            LocalDirectoryRepository repository;
            Guid? keyId = null;
            try
            {
                if (import)
                {
                    // Added as it is: an encrypted one with the key its repo.json names, from the key list.
                    var descriptor = await LocalDirectoryRepository.ReadDescriptorAsync(path, ct);
                    Storage.Remote.RepositoryKeyArgs? found = null;
                    if (descriptor.Encryption is { } encryption)
                    {
                        if (await keys.ByFingerprintAsync(encryption.Fingerprint, descriptor.RepositoryId, ct) is not { } byFingerprint)
                        {
                            return Results.Problem(keys.Want(encryption, $"The repository at {path}"), statusCode: StatusCodes.Status409Conflict);
                        }

                        (keyId, found) = byFingerprint;
                    }

                    using var key = found?.ToKey();
                    repository = await LocalDirectoryRepository.OpenAsync(path, ct, time, key);
                }
                else
                {
                    Storage.Crypto.RepositoryEncryptionSetup? setup = null;
                    if (request.EncryptionKeyId is { } chosen)
                    {
                        (setup, _) = await keys.SetupAsync(chosen, Guid.CreateVersion7(), ct);
                        keyId = chosen;
                    }

                    using (setup?.Key)
                    {
                        repository = await LocalDirectoryRepository.CreateAsync(path, ct, request.ChunkSizeKiB * 1024, request.CompressionLevel, time, request.PackSizeMiB * 1024L * 1024, setup);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
            {
                return Results.Problem($"The directory cannot be used: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
            }

            BackupRepositoryEntity created;
            await using (repository)
            {
                if (await db.Repositories.AnyAsync(r => r.RepositoryUuid == repository.Info.RepositoryId, ct))
                {
                    return Results.Problem("This repository is already registered.", statusCode: StatusCodes.Status409Conflict);
                }

                var stats = repository.GetStorageStats();
                var entity = new BackupRepositoryEntity
                {
                    Name = request.Name,
                    Path = path,
                    RepositoryUuid = repository.Info.RepositoryId,
                    ChunkSize = repository.Info.ChunkSize,
                    CompressionLevel = repository.Info.CompressionLevel,
                    MaxConcurrentTasks = request.MaxConcurrentTasks,
                    TotalBytes = stats.TotalBytes,
                    FreeBytes = stats.FreeBytes,
                    EncryptionKeyId = keyId,
                    EncryptionFingerprint = repository.Descriptor.Encryption?.Fingerprint,
                };
                db.Repositories.Add(entity);
                await db.SaveChangesAsync(ct);
                if (import)
                {
                    _ = await ImportRestorePointsAsync(entity.Id, repository, db, time, ct);
                }

                created = entity;
            }

            // Only now: reading the restore points' SQL Server snapshots opens the repository again, which its owner
            // lock refuses while it is open here.
            if (import)
            {
                await backfill.RecordSnapshotFullsAsync(ct);
            }

            var (format, packSize) = RepositoryVolumes.ReadFormat(created.Path);
            return Results.Created($"/api/repositories/{created.Id}", created.ToDto(0, 0, format, packSize));
        });

        repositories.MapPost("/object-store/probe", async (ObjectStoreRequestDto request, Guid? repositoryId, AppDbContext db, ObjectStoreRepositories objectStores,
            CredentialProtector protector, CancellationToken ct) =>
        {
            // A test creates nothing: compliance is confirmed when the repository is added, not before its bucket is tested.
            if (ObjectStoreSettingsOf(request with { ConfirmCompliance = true }, 0, out var problem) is not { } settings)
            {
                return Results.ValidationProblem(problem!);
            }

            // Testing a repository's new settings without typing its secret again.
            var secret = request.SecretKey;
            if (string.IsNullOrEmpty(secret) && repositoryId is { } existing)
            {
                secret = await db.Repositories.Where(r => r.Id == existing).Select(r => r.Credential!.ProtectedSecret).FirstOrDefaultAsync(ct) is { } stored ? protector.Unprotect(stored) : null;
            }

            return string.IsNullOrEmpty(secret)
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(ObjectStoreRequestDto.SecretKey)] = ["The secret key is needed."] })
                : Results.Ok(await objectStores.ProbeAsync(settings, request.AccessKey, secret, ct));
        })
        .WithDescription("Looks at a bucket's prefix before a repository on object storage is added or changed: the endpoint's certificate (to pin it), whether the keys work, and whether the prefix is empty, holds a repository (and who holds it now) or other objects. With repositoryId and no secret key, the stored one is used.");

        repositories.MapPut("/{id:guid}/object-store", async (Guid id, ObjectStoreRequestDto request, AppDbContext db, ObjectStoreRepositories objectStores, CredentialProtector protector,
            RepositoryManager manager, TimeProvider time, CancellationToken ct) =>
        {
            var entity = await db.Repositories.Include(r => r.Credential).FirstOrDefaultAsync(r => r.Id == id, ct);
            if (entity is not { Kind: RepositoryKind.ObjectStore, ObjectStore: { } current, Credential: { } credential })
            {
                return entity is null ? Results.NotFound() : Results.Problem($"{entity.Name} is not on object storage.", statusCode: StatusCodes.Status409Conflict);
            }

            if (ObjectStoreSettingsOf(request with { ObjectLockMode = null }, current.PackTargetSize, out var problem) is not { } changed)
            {
                return Results.ValidationProblem(problem!);
            }

            // Object Lock is the repository's own (its repo.json): it stays as it is.
            var settings = changed.WithLock(current.LockSettings());
            var secret = string.IsNullOrEmpty(request.SecretKey) ? protector.Unprotect(credential.ProtectedSecret) : request.SecretKey;

            // Held by a proxy: the proxy (which may reach the bucket where this server cannot) opens it with the new settings,
            // and they stay only when that works and finds this repository.
            if (entity.HostProxyId is { } holder)
            {
                var (previous, previousPath, previousKey, previousSecret) = (current, entity.Path, credential.Username, credential.ProtectedSecret);
                await manager.CloseOnProxyAsync(id, holder, ct);
                entity.ObjectStore = settings;
                entity.Path = ObjectStorePath(settings);
                credential.Username = request.AccessKey.Trim();
                credential.ProtectedSecret = protector.Protect(secret);
                credential.UpdatedUtc = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
                try
                {
                    await manager.GetAsync(id, ct);
                }
                catch (RepositoryUnavailableException ex) when (ex.InnerException is RepositoryTamperedException tampered && tampered.RepositoryId == entity.RepositoryUuid)
                {
                    // Found there, attacked: the new keys stay (changing them is the first thing to do), the rollback follows.
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException)
                {
                    await manager.CloseOnProxyAsync(id, holder, ct);
                    (entity.ObjectStore, entity.Path, credential.Username, credential.ProtectedSecret) = (previous, previousPath, previousKey, previousSecret);
                    await db.SaveChangesAsync(ct);
                    return Results.Problem($"The proxy cannot open {entity.Name} with these settings: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
                }

                return Results.Ok(entity.ToDto(0, 0, RepositoryDescriptor.PackFormatVersion, settings.PackTargetSize));
            }

            // Another place must hold this very repository (moved with the data, a new endpoint name, new keys); attacked
            // there, its keys can be changed before it is rolled back.
            var probe = await objectStores.ProbeAsync(settings, request.AccessKey, secret, ct);
            if (probe.State is not ("Repository" or "Attacked") || probe.RepositoryId != entity.RepositoryUuid)
            {
                return Results.Problem(
                    probe.State == "Repository" ? $"{settings.Bucket}/{settings.Prefix} holds another repository ({probe.RepositoryId}), not {entity.Name}." : probe.Message,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await manager.CloseAsync(id);
            entity.ObjectStore = settings;
            entity.Path = ObjectStorePath(settings);
            credential.Username = request.AccessKey.Trim();
            credential.ProtectedSecret = protector.Protect(secret);
            credential.UpdatedUtc = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return Results.Ok(entity.ToDto(0, 0, RepositoryDescriptor.PackFormatVersion, settings.PackTargetSize));
        })
        .WithDescription("Changes a repository on object storage: endpoint, bucket and prefix (they must hold this repository), trust, keys (an empty secret keeps the stored one), quota and repacking. It is opened again with the new settings.");

        repositories.MapPost("/{id:guid}/object-store/rollback", async (Guid id, ObjectStoreRollbackRequestDto request, RepositoryManager manager, CancellationToken ct) =>
        {
            try
            {
                var result = await manager.RollbackObjectStoreAsync(id, request.To, request.Preview, ct);
                return Results.Ok(new ObjectStoreRollbackDto(
                    result.To, result.Preview, result.Objects, result.Restored, result.CopiedBack, result.Hidden, result.VersionsRemoved, result.RestorePoints, result.Locked, result.Summary));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(ObjectStoreRollbackRequestDto.To)] = [ex.Message.Split(" (Parameter", 2)[0]] });
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        })
        .WithDescription(
            "Rolls a repository with S3 Object Lock back to how its bucket was at To, after objects were deleted or overwritten outside this server: for each object " +
            "the version current then becomes current again (newer versions and delete markers deleted, or the old version copied back over a newer locked one), " +
            "objects made later are deleted or hidden, the index is rebuilt from the packs when it opens. Preview: only says what it would do. The repository is " +
            "closed meanwhile; on a proxy the proxy runs it.");

        repositories.MapPost("/{id:guid}/gc", async (Guid id, AppDbContext db, SessionQueue queue, CancellationToken ct) =>
        {
            if (await db.Repositories.FindAsync([id], ct) is not { } repository)
            {
                return Results.NotFound();
            }

            // A scale-out repository: one maintenance session per extent (in maintenance ones are left out).
            var targets = repository.Kind == RepositoryKind.ScaleOut
                ? await db.Repositories.Where(r => r.ScaleOutId == id && !r.Maintenance).OrderBy(r => r.Name).ToListAsync(ct)
                : [repository];
            Guid? first = null;
            foreach (var target in targets)
            {
                var queued = await queue.EnqueueMaintenanceAsync(target.Id, target.Name, "User", ct);
                first ??= queued;
            }

            return first is { } started ? Results.Ok(new StartedDto(started)) : Results.Problem($"{repository.Name} has no extent that is not in maintenance.", statusCode: StatusCodes.Status409Conflict);
        });

        repositories.MapPost("/{id:guid}/packs", async (Guid id, ConvertRepositoryDto request, AppDbContext db, RepositoryManager manager, SessionQueue queue, CancellationToken ct) =>
        {
            if (await db.Repositories.FindAsync([id], ct) is not { } repository)
            {
                return Results.NotFound();
            }

            if (request.PackSizeMiB is < 16 or > 512)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(ConvertRepositoryDto.PackSizeMiB)] = ["The pack size must be between 16 and 512 MiB."] });
            }

            var (format, _) = RepositoryVolumes.ReadFormat(repository);
            var open = manager.TryGetOpen(id);
            if (format == 2 && open is IRepositoryMaintenance { LooseChunksMayExist: false })
            {
                return Results.Problem($"Repository '{repository.Name}' ({repository.Path}) already uses pack files.", statusCode: StatusCodes.Status409Conflict);
            }

            var session = await queue.EnqueueMaintenanceAsync(id, repository.Name, "User", ct, new MaintenanceRequest(ConvertToPacks: true, request.PackSizeMiB * 1024L * 1024));
            return Results.Ok(new StartedDto(session));
        })
        .WithDescription(
            "Converts a repository with one file per chunk (format 1) to pack files (format 2) in a maintenance session: new chunks go into packs at once, " +
            "the existing ones are packed in runs of at most Engine:PackLooseMaxDuration, newest restore points first. Older versions of backdafuckup cannot open " +
            "a converted repository. On a converted repository whose packing is not finished it queues the next run.");

        repositories.MapPost("/{id:guid}/rescan", async (Guid id, AppDbContext db, RepositoryManager manager, TimeProvider time, Sql.SqlCatalogBackfill backfill, CancellationToken ct) =>
        {
            var ids = await db.Repositories.Where(r => r.ScaleOutId == id && !r.Maintenance).Select(r => r.Id).ToListAsync(ct);
            if (ids.Count == 0)
            {
                ids.Add(id);
            }

            var (imported, elsewhere) = (0, 0);
            foreach (var repositoryId in ids)
            {
                var repository = await manager.GetAsync(repositoryId, ct);
                var (added, other) = await ImportRestorePointsAsync(repositoryId, repository, db, time, ct);
                (imported, elsewhere) = (imported + added, elsewhere + other);
            }

            await backfill.RecordSnapshotFullsAsync(ct);
            return Results.Ok(new { imported, elsewhere });
        })
        .WithDescription("Adds restore points and SQL Server backups found in the directory (or each extent) but missing in the catalog. elsewhere: copies of ones the catalog has in another repository (left by a move, or a copied directory); they are not added.");

        repositories.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, RepositoryManager manager, FileRestore.FileRestoreMounts mounts, Proxies.ProxyAgents proxies, CancellationToken ct) =>
        {
            // Checked first: a published database is the more urgent reason (the jobs may be removed meanwhile).
            if (await db.Sessions.AnyAsync(
                    s => s.RepositoryId == id && (s.Kind == SessionKind.SqlPublish || s.Kind == SessionKind.SqlRestore || s.Kind == SessionKind.SqlExport) &&
                         (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping),
                    ct))
            {
                return Results.Problem("SQL Server databases from this repository are published, being restored or exported; unpublish or stop them under History first.", statusCode: StatusCodes.Status409Conflict);
            }

            if (await db.Jobs.AnyAsync(j => j.RepositoryId == id, ct))
            {
                return Results.Problem("The repository is still used by backup jobs.", statusCode: StatusCodes.Status409Conflict);
            }

            // A copy job's target: the catalog refuses the delete anyway, so say why instead of failing on the foreign key.
            if (await db.CopyJobs.Where(c => c.TargetRepositoryId == id).Select(c => c.Name).ToListAsync(ct) is { Count: > 0 } copyJobs)
            {
                return Results.Problem($"The repository is the target of the copy job{(copyJobs.Count == 1 ? "" : "s")} {string.Join(", ", copyJobs)}; change or delete {(copyJobs.Count == 1 ? "it" : "them")} first.", statusCode: StatusCodes.Status409Conflict);
            }

            if (await db.Repositories.FindAsync([id], ct) is not { } entity)
            {
                return Results.NotFound();
            }

            if (entity.Kind == RepositoryKind.ScaleOut)
            {
                return await RemoveScaleOutAsync(entity, db, manager, mounts, proxies, ct);
            }

            if (entity.ScaleOutId is { } scaleOutId)
            {
                // An extent goes only empty: its restore points would otherwise vanish from the catalog.
                // The last extent first: it cannot be evacuated (there is nowhere to go), only removed with its scale-out repository.
                var reason =
                    !await db.Repositories.AnyAsync(r => r.ScaleOutId == scaleOutId && r.Id != id, ct)
                        ? $"{entity.Name} is the last extent of its scale-out repository: remove the scale-out repository instead, which removes its extents with it."
                    : await db.RestorePoints.AnyAsync(r => r.RepositoryId == id, ct) || await db.SqlBackups.AnyAsync(b => b.RepositoryId == id, ct)
                        ? $"{entity.Name} still holds restore points or SQL Server backups: evacuate it first."
                    : await db.ChainPlacements.AnyAsync(p => p.ExtentId == id, ct)
                        ? $"Chains are still placed on {entity.Name}: evacuate it first."
                    : await db.RepositoryMoveItems.AnyAsync(m => (m.SourceExtentId == id || m.TargetExtentId == id) && (m.State == MoveItemState.Copied || m.State == MoveItemState.Switched || m.State == MoveItemState.Abandoned), ct)
                        ? $"Copies of a move on {entity.Name} are not cleaned up yet; try again in a few minutes."
                    : await db.Sessions.AnyAsync(s => s.Kind == SessionKind.RepositoryMove && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), ct)
                        ? "A move between extents is running; remove the extent when it has finished."
                    : null;
                if (reason is not null)
                {
                    return Results.Problem(reason, statusCode: StatusCodes.Status409Conflict);
                }
            }

            if (mounts.HasMounts(id))
            {
                return Results.Problem("File browsers are open on restore points of this repository; close them under History first.", statusCode: StatusCodes.Status409Conflict);
            }

            if (entity.HostProxyId is { } holder)
            {
                await manager.CloseOnProxyAsync(id, holder, ct);
            }
            else
            {
                await manager.CloseAsync(id);
            }

            await db.RestorePoints.Where(r => r.RepositoryId == id).ExecuteDeleteAsync(ct);
            await db.SqlBackups.Where(b => b.RepositoryId == id).ExecuteDeleteAsync(ct);
            await db.Repositories.Where(r => r.Id == id).ExecuteDeleteAsync(ct);
            if (entity.CredentialId is { } credentialId)
            {
                await db.Credentials.Where(c => c.Id == credentialId && c.Kind == CredentialKind.ObjectStorage).ExecuteDeleteAsync(ct);
            }

            if (entity.HostProxyId is { } host)
            {
                await proxies.RepositoryRemovedAsync(host, ct);
            }

            return Results.NoContent(); // The data on disk (or in the bucket) is kept; it can be imported again.
        });
    }

    /// <summary>
    /// Removes a scale-out repository and its extents from the console together (jobs and copy jobs that use it are refused
    /// before): their restore points and SQL Server backups leave the catalog, with the placements of the chains and the
    /// records of moves. The data stays on the extents' volumes; each extent can be imported again as a repository.
    /// </summary>
    private static async Task<IResult> RemoveScaleOutAsync(
        BackupRepositoryEntity scaleOut, AppDbContext db, RepositoryManager manager, FileRestore.FileRestoreMounts mounts, Proxies.ProxyAgents proxies, CancellationToken ct)
    {
        var extents = await db.Repositories.Where(r => r.ScaleOutId == scaleOut.Id).ToListAsync(ct);
        if (await db.Sessions.AnyAsync(s => s.Kind == SessionKind.RepositoryMove && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), ct))
        {
            return Results.Problem("A move between extents is running; remove the scale-out repository when it has finished.", statusCode: StatusCodes.Status409Conflict);
        }

        var ids = extents.Select(e => e.Id).Append(scaleOut.Id).ToList();
        if (ids.Any(mounts.HasMounts))
        {
            return Results.Problem("File browsers are open on restore points of this repository; close them under History first.", statusCode: StatusCodes.Status409Conflict);
        }

        foreach (var extent in extents)
        {
            if (extent.HostProxyId is { } holder)
            {
                await manager.CloseOnProxyAsync(extent.Id, holder, ct);
            }
            else
            {
                await manager.CloseAsync(extent.Id);
            }
        }

        await manager.CloseAsync(scaleOut.Id);
        await db.RepositoryMoveItems.Where(m => m.ScaleOutId == scaleOut.Id).ExecuteDeleteAsync(ct);
        await db.ChainPlacements.Where(p => p.ScaleOutId == scaleOut.Id).ExecuteDeleteAsync(ct);
        await db.RestorePoints.Where(r => ids.Contains(r.RepositoryId)).ExecuteDeleteAsync(ct);
        await db.SqlBackups.Where(b => ids.Contains(b.RepositoryId)).ExecuteDeleteAsync(ct);
        await db.Repositories.Where(r => r.ScaleOutId == scaleOut.Id).ExecuteDeleteAsync(ct);
        await db.Repositories.Where(r => r.Id == scaleOut.Id).ExecuteDeleteAsync(ct);
        foreach (var holder in extents.Where(e => e.HostProxyId is not null).Select(e => e.HostProxyId!.Value).Distinct())
        {
            await proxies.RepositoryRemovedAsync(holder, ct);
        }

        return Results.NoContent();
    }

    /// <summary>"s3://bucket/prefix", the place a repository on object storage shows as its path.</summary>
    private static string ObjectStorePath(ObjectStoreSettings settings) =>
        $"s3://{settings.Bucket}{(settings.Prefix.Length > 0 ? "/" + settings.Prefix : string.Empty)}";

    /// <summary>The settings of a request, checked; null and the problems when it is not valid.</summary>
    private static ObjectStoreSettings? ObjectStoreSettingsOf(ObjectStoreRequestDto request, long packTargetSize, out Dictionary<string, string[]>? problem)
    {
        var problems = new Dictionary<string, string[]>();
        if (!Enum.TryParse<Core.Hypervisor.TlsTrustMode>(request.TrustMode, ignoreCase: true, out var trust))
        {
            problems[nameof(ObjectStoreRequestDto.TrustMode)] = ["SystemCa or Pinned."];
        }

        if (request.MinRepackAgeDays is < 0 or > 3650)
        {
            problems[nameof(ObjectStoreRequestDto.MinRepackAgeDays)] = ["0 to 3650 days."];
        }

        if (request.RepackUnusedPercent is < 20 or > 100)
        {
            problems[nameof(ObjectStoreRequestDto.RepackUnusedPercent)] = ["20 to 100 %."];
        }

        if (request.QuotaGiB is <= 0)
        {
            problems[nameof(ObjectStoreRequestDto.QuotaGiB)] = ["More than 0 GiB, or empty for no limit."];
        }

        // S3 Object Lock (spec 2026-12-09-2316): Compliance only when confirmed, since nobody can undo it.
        string? lockMode = null;
        if (!string.IsNullOrWhiteSpace(request.ObjectLockMode))
        {
            lockMode = request.ObjectLockMode.Trim().ToLowerInvariant();
            if (lockMode is not (RepositoryObjectLock.Compliance or RepositoryObjectLock.Governance))
            {
                problems[nameof(ObjectStoreRequestDto.ObjectLockMode)] = ["Compliance, Governance, or empty for none."];
            }
            else if (lockMode == RepositoryObjectLock.Compliance && !request.ConfirmCompliance)
            {
                problems[nameof(ObjectStoreRequestDto.ConfirmCompliance)] =
                    ["In compliance mode nobody can delete a restore point before its time, not even the provider's administrators, and the time cannot be shortened: confirm it."];
            }

            if (request.ImmutableDays is < RepositoryObjectLock.MinDays or > RepositoryObjectLock.MaxDays)
            {
                problems[nameof(ObjectStoreRequestDto.ImmutableDays)] = [$"{RepositoryObjectLock.MinDays} to {RepositoryObjectLock.MaxDays} days."];
            }
        }

        var settings = new ObjectStoreSettings
        {
            Endpoint = request.Endpoint.Trim(),
            Region = string.IsNullOrWhiteSpace(request.Region) ? "us-east-1" : request.Region.Trim(),
            Bucket = request.Bucket.Trim(),
            Prefix = request.Prefix.Trim().Trim('/'),
            PathStyle = request.PathStyle,
            ChecksumsWhenRequired = request.ChecksumsWhenRequired,
            TrustMode = trust,
            PinnedSpkiSha256 = [.. request.PinnedSpkiSha256.Select(p => p.Trim().ToLowerInvariant()).Where(p => p.Length > 0).Distinct()],
            QuotaBytes = request.QuotaGiB is { } quota ? quota << 30 : null,
            MinRepackAgeDays = request.MinRepackAgeDays,
            RepackUnusedPercent = request.RepackUnusedPercent,
            PackTargetSize = packTargetSize,
            ObjectLockMode = lockMode,
            ImmutableDays = lockMode is null ? 0 : request.ImmutableDays,
        };
        try
        {
            _ = ObjectStoreRepositories.Settings(settings, request.AccessKey, request.SecretKey is { Length: > 0 } secret ? secret : "-");
        }
        catch (ArgumentException ex)
        {
            problems[ex.ParamName ?? nameof(ObjectStoreRequestDto.Endpoint)] = [ex.Message];
        }

        problem = problems.Count > 0 ? problems : null;
        return problem is null ? settings : null;
    }

    /// <summary>
    /// A repository on S3-compatible object storage (spec 2026-11-27-0924): created in an empty prefix, or the one found
    /// there opened and its restore points imported; its keys are kept as a protected credential.
    /// </summary>
    private static async Task<IResult> CreateOnObjectStoreAsync(
        CreateRepositoryDto request, ObjectStoreRequestDto objectStore, AppDbContext db, ObjectStoreRepositories objectStores, CredentialProtector protector,
        RepositoryManager manager, RepositoryKeys keys, TimeProvider time, Sql.SqlCatalogBackfill backfill, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(objectStore.SecretKey))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(ObjectStoreRequestDto.SecretKey)] = ["The secret key is needed."] });
        }

        if (ObjectStoreSettingsOf(objectStore, request.PackSizeMiB * 1024L * 1024, out var problem) is not { } settings)
        {
            return Results.ValidationProblem(problem!);
        }

        var path = ObjectStorePath(settings);
        if (await db.Repositories.AnyAsync(r => r.Kind == RepositoryKind.ObjectStore && r.Path == path, ct))
        {
            return Results.Problem($"A repository at {path} is registered already.", statusCode: StatusCodes.Status409Conflict);
        }

        var id = Guid.CreateVersion7();
        LocalDirectoryRepository repository;
        bool imported;
        Guid? keyId = null;
        Storage.Crypto.RepositoryEncryptionSetup? setup = null;
        try
        {
            if (request.EncryptionKeyId is { } chosen)
            {
                (setup, _) = await keys.SetupAsync(chosen, Guid.CreateVersion7(), ct);
            }

            (repository, imported) = await objectStores.CreateOrOpenAsync(
                id, settings, objectStore.AccessKey, objectStore.SecretKey, request.ChunkSizeKiB * 1024, request.CompressionLevel, settings.PackTargetSize, objectStore.TakeOver, ct,
                setup,
                async descriptor =>
                {
                    // An encrypted repository there: the key its repo.json names, from the key list (else it asks for it).
                    if (await keys.ByFingerprintAsync(descriptor.Encryption!.Fingerprint, descriptor.RepositoryId, ct) is not { } found)
                    {
                        return null;
                    }

                    keyId = found.KeyId;
                    return found.Args.ToKey();
                });
            keyId = imported ? keyId : request.EncryptionKeyId;
        }
        catch (RepositoryKeyRequiredException ex)
        {
            return Results.Problem(keys.Want(ex.Encryption, $"The repository at {path} ({settings.Endpoint})"), statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            return Results.Problem($"{path} at {settings.Endpoint} cannot be used: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
        }
        finally
        {
            setup?.Key.Dispose();
        }

        BackupRepositoryEntity entity;
        await using (repository)
        {
            if (await db.Repositories.AnyAsync(r => r.RepositoryUuid == repository.Info.RepositoryId, ct))
            {
                return Results.Problem("This repository is already registered.", statusCode: StatusCodes.Status409Conflict);
            }

            var now = time.GetUtcNow();
            var credential = new Credential
            {
                Kind = CredentialKind.ObjectStorage,
                Username = objectStore.AccessKey.Trim(),
                ProtectedSecret = protector.Protect(objectStore.SecretKey),
                Description = $"Repository {request.Name} ({path})",
                CreatedUtc = now,
                UpdatedUtc = now,
            };
            var stats = repository.GetStorageStats();
            entity = new BackupRepositoryEntity
            {
                Id = id,
                Name = request.Name,
                Kind = RepositoryKind.ObjectStore,
                Path = path,
                RepositoryUuid = repository.Info.RepositoryId,
                ChunkSize = repository.Info.ChunkSize,
                CompressionLevel = repository.Info.CompressionLevel,
                MaxConcurrentTasks = request.MaxConcurrentTasks,
                TotalBytes = stats.TotalBytes,
                FreeBytes = stats.FreeBytes == long.MaxValue ? null : stats.FreeBytes,
                State = RepositoryState.Online,
                ObjectStore = (settings with { PackTargetSize = repository.PackTargetSize }).WithLock(repository.Descriptor.ObjectLock),
                Credential = credential,
                EncryptionKeyId = keyId,
                EncryptionFingerprint = repository.Descriptor.Encryption?.Fingerprint,
            };
            db.Repositories.Add(entity);
            await db.SaveChangesAsync(ct);
            if (imported)
            {
                _ = await ImportRestorePointsAsync(entity.Id, repository, db, time, ct);
            }
        }

        // Only now: the snapshot fulls of imported restore points are read through the repository manager.
        if (imported)
        {
            await backfill.RecordSnapshotFullsAsync(ct);
        }

        return Results.Created($"/api/repositories/{entity.Id}", entity.ToDto(0, 0, repository.FormatVersion, entity.ObjectStore.PackTargetSize));
    }

    /// <summary>
    /// A repository on S3-compatible object storage held by a backup proxy (spec 2026-11-27-0924): the proxy reaches the
    /// bucket itself (e.g. from a DMZ), creates the repository in the empty folder or opens the one there, and holds it; the
    /// keys go to it over its repository connection and are kept here as a protected credential.
    /// </summary>
    private static async Task<IResult> CreateOnProxyObjectStoreAsync(
        CreateRepositoryDto request, ObjectStoreRequestDto objectStore, Guid proxyId, AppDbContext db, Proxies.ProxyAgents proxies, CredentialProtector protector,
        RepositoryManager manager, RepositoryKeys keys, TimeProvider time, Sql.SqlCatalogBackfill backfill, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(objectStore.SecretKey))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(ObjectStoreRequestDto.SecretKey)] = ["The secret key is needed."] });
        }

        if (ObjectStoreSettingsOf(objectStore, request.PackSizeMiB * 1024L * 1024, out var problem) is not { } settings)
        {
            return Results.ValidationProblem(problem!);
        }

        var path = ObjectStorePath(settings);
        if (await db.Repositories.AnyAsync(r => r.Kind == RepositoryKind.ObjectStore && r.Path == path, ct))
        {
            return Results.Problem($"A repository at {path} is registered already.", statusCode: StatusCodes.Status409Conflict);
        }

        if (proxies.Connected().FirstOrDefault(p => p.Id == proxyId) is not { } proxy)
        {
            return Results.Problem("That proxy is not connected.", statusCode: StatusCodes.Status409Conflict);
        }

        if (!proxy.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryObjectStore, StringComparer.Ordinal))
        {
            return Results.Problem($"The agent of proxy {proxy.Name} cannot hold repositories on object storage yet; it can after its next update.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.EncryptionKeyId is not null && !proxy.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryEncryption, StringComparer.Ordinal))
        {
            return Results.Problem($"The agent of proxy {proxy.Name} cannot hold encrypted repositories yet; it can after its next update.", statusCode: StatusCodes.Status400BadRequest);
        }

        // An older agent would write the repository unlocked.
        if (settings.ObjectLockMode is not null && !proxy.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryObjectLock, StringComparer.Ordinal))
        {
            return Results.Problem($"The agent of proxy {proxy.Name} cannot hold repositories with S3 Object Lock yet; it can after its next update.", statusCode: StatusCodes.Status400BadRequest);
        }

        Storage.Remote.RepositoryCaller caller;
        try
        {
            caller = await proxies.EnsureRepositoryConnectionAsync(proxyId, ct);
        }
        catch (Proxies.ProxyRequestException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.StatusCode);
        }

        var id = Guid.CreateVersion7();
        var (opened, keyId, refused) = await CreateOnHostAsync(
            caller,
            new Storage.Remote.CreateArgs(
                id, path, request.ChunkSizeKiB * 1024, request.CompressionLevel, settings.PackTargetSize,
                ObjectStoreRepositories.Args(settings, objectStore.AccessKey, objectStore.SecretKey, proxyId, proxy.Name, objectStore.TakeOver)),
            request.EncryptionKeyId, keys, $"Proxy {proxy.Name} cannot use {path} at {settings.Endpoint}", $"The repository at {path} ({settings.Endpoint})", ct);
        if (refused is not null)
        {
            return refused;
        }

        if (await db.Repositories.AnyAsync(r => r.RepositoryUuid == opened.RepositoryUuid, ct))
        {
            await caller.CallAsync(Storage.Remote.RepoOp.Close, new Storage.Remote.RepoArgs(id), ct);
            return Results.Problem("This repository is already registered.", statusCode: StatusCodes.Status409Conflict);
        }

        var now = time.GetUtcNow();
        var entity = new BackupRepositoryEntity
        {
            Id = id,
            Name = request.Name,
            Kind = RepositoryKind.ObjectStore,
            Path = path,
            HostProxyId = proxyId,
            RepositoryUuid = opened.RepositoryUuid,
            ChunkSize = opened.ChunkSize,
            CompressionLevel = opened.CompressionLevel,
            MaxConcurrentTasks = request.MaxConcurrentTasks,
            TotalBytes = opened.TotalBytes,
            FreeBytes = opened.FreeBytes == long.MaxValue ? null : opened.FreeBytes,
            State = RepositoryState.Online,
            ObjectStore = (settings with { PackTargetSize = opened.PackTargetSize }).WithLock(opened.ObjectLock),
            Credential = new Credential
            {
                Kind = CredentialKind.ObjectStorage,
                Username = objectStore.AccessKey.Trim(),
                ProtectedSecret = protector.Protect(objectStore.SecretKey),
                Description = $"Repository {request.Name} ({path}, proxy {proxy.Name})",
                CreatedUtc = now,
                UpdatedUtc = now,
            },
            EncryptionKeyId = keyId,
            EncryptionFingerprint = opened.EncryptionFingerprint,
        };
        db.Repositories.Add(entity);
        await db.SaveChangesAsync(ct);
        if (opened.Imported)
        {
            _ = await ImportRestorePointsAsync(entity.Id, await manager.GetAsync(entity.Id, ct), db, time, ct);
            await backfill.RecordSnapshotFullsAsync(ct);
        }

        return Results.Created($"/api/repositories/{entity.Id}", entity.ToDto(0, 0, opened.FormatVersion, opened.PackTargetSize));
    }

    /// <summary>
    /// Has the proxy create the repository (encrypted with key <paramref name="keyId"/>, spec 2026-12-09-2316), or open
    /// the one at the place. An encrypted one found there is opened with the key its repo.json names, from the key list;
    /// without it the answer says which key to add. <c>Refused</c>: the problem to answer with.
    /// </summary>
    private static async Task<(Storage.Remote.OpenedRepository Opened, Guid? KeyId, IResult? Refused)> CreateOnHostAsync(
        Storage.Remote.RepositoryCaller caller, Storage.Remote.CreateArgs args, Guid? keyId, RepositoryKeys keys, string cannot, string what, CancellationToken ct)
    {
        try
        {
            var encryption = keyId is { } chosen ? await keys.ArgsAsync(chosen, Guid.CreateVersion7(), ct) : null;
            Storage.Remote.OpenedRepository opened;
            try
            {
                opened = await caller.CallAsync<Storage.Remote.OpenedRepository>(Storage.Remote.RepoOp.Create, args with { Encryption = encryption }, ct);
            }
            catch (RepositoryKeyRequiredException ex)
            {
                if (await keys.ByFingerprintAsync(ex.Encryption.Fingerprint, ex.RepositoryId, ct) is not { } found)
                {
                    return (null!, null, Results.Problem(keys.Want(ex.Encryption, what), statusCode: StatusCodes.Status409Conflict));
                }

                opened = await caller.CallAsync<Storage.Remote.OpenedRepository>(Storage.Remote.RepoOp.Create, args with { Encryption = found.Args }, ct);
                return (opened, found.KeyId, null);
            }

            if (!opened.Imported && encryption is not null && !string.Equals(opened.EncryptionFingerprint, encryption.Fingerprint, StringComparison.Ordinal))
            {
                // An agent from before encryption at rest ignores the key: what it made is not what was asked for.
                await caller.CallAsync(Storage.Remote.RepoOp.Close, new Storage.Remote.RepoArgs(args.RepositoryId), ct);
                return (null!, null, Results.Problem(
                    $"{cannot}: its agent created the repository at {opened.Location} without encryption. Update the agent, then delete that directory and add the repository again.",
                    statusCode: StatusCodes.Status409Conflict));
            }

            return (opened, opened.Imported ? null : keyId, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            return (null!, null, Results.Problem($"{cannot}: {ex.Message}", statusCode: StatusCodes.Status400BadRequest));
        }
    }

    /// <summary>
    /// A repository on a backup proxy (spec 2026-11-24-1246): the proxy's agent creates it at the path on its machine (or
    /// opens the one there, whose restore points are imported) and holds it from then on.
    /// </summary>
    private static async Task<IResult> CreateOnProxyAsync(
        CreateRepositoryDto request, Guid proxyId, AppDbContext db, Proxies.ProxyAgents proxies, RepositoryManager manager, RepositoryKeys keys, TimeProvider time,
        Sql.SqlCatalogBackfill backfill, CancellationToken ct)
    {
        var path = request.Path.Trim();
        if (path.Length == 0 || !(path.StartsWith('/') || (path.Length > 2 && path[1] == ':' && path[2] is '\\' or '/')))
        {
            return Results.Problem($"'{path}' is no absolute path on the proxy (/srv/backups/repo1, or R:\\repo1).", statusCode: StatusCodes.Status400BadRequest);
        }

        if (await db.Repositories.AnyAsync(r => r.HostProxyId == proxyId && r.Path == path, ct))
        {
            return Results.Problem($"A repository at {path} on that proxy is registered already.", statusCode: StatusCodes.Status409Conflict);
        }

        Storage.Remote.RepositoryCaller caller;
        try
        {
            caller = await proxies.EnsureRepositoryConnectionAsync(proxyId, ct);
        }
        catch (Proxies.ProxyRequestException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.StatusCode);
        }

        if (request.EncryptionKeyId is not null && proxies.Connected().FirstOrDefault(p => p.Id == proxyId) is { } connected
            && !connected.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryEncryption, StringComparer.Ordinal))
        {
            return Results.Problem($"The agent of proxy {connected.Name} cannot hold encrypted repositories yet; it can after its next update.", statusCode: StatusCodes.Status400BadRequest);
        }

        var id = Guid.CreateVersion7();
        var (opened, keyId, refused) = await CreateOnHostAsync(
            caller, new Storage.Remote.CreateArgs(id, path, request.ChunkSizeKiB * 1024, request.CompressionLevel, request.PackSizeMiB * 1024L * 1024),
            request.EncryptionKeyId, keys, $"The directory {path} on the proxy cannot be used", $"The repository at {path} on the proxy", ct);
        if (refused is not null)
        {
            return refused;
        }

        if (await db.Repositories.AnyAsync(r => r.RepositoryUuid == opened.RepositoryUuid, ct))
        {
            await caller.CallAsync(Storage.Remote.RepoOp.Close, new Storage.Remote.RepoArgs(id), ct);
            return Results.Problem("This repository is already registered.", statusCode: StatusCodes.Status409Conflict);
        }

        var entity = new BackupRepositoryEntity
        {
            Id = id,
            Name = request.Name,
            Path = opened.Location,
            HostProxyId = proxyId,
            RepositoryUuid = opened.RepositoryUuid,
            ChunkSize = opened.ChunkSize,
            CompressionLevel = opened.CompressionLevel,
            MaxConcurrentTasks = request.MaxConcurrentTasks,
            TotalBytes = opened.TotalBytes,
            FreeBytes = opened.FreeBytes,
            State = RepositoryState.Online,
            EncryptionKeyId = keyId,
            EncryptionFingerprint = opened.EncryptionFingerprint,
        };
        db.Repositories.Add(entity);
        await db.SaveChangesAsync(ct);
        if (opened.Imported)
        {
            _ = await ImportRestorePointsAsync(entity.Id, await manager.GetAsync(entity.Id, ct), db, time, ct);
            await backfill.RecordSnapshotFullsAsync(ct);
        }

        return Results.Created($"/api/repositories/{entity.Id}", entity.ToDto(0, 0, opened.FormatVersion, opened.PackTargetSize));
    }

    public static async Task<List<RepositoryDto>> ListRepositoriesAsync(AppDbContext db, RepositoryManager manager, ScaleOut.IVolumeSpace volumes, CancellationToken ct)
    {
        var repositories = await db.Repositories.Include(r => r.Credential).OrderBy(r => r.Name).ToListAsync(ct);
        var stats = await db.RestorePoints.Where(r => r.State == RestorePointState.Available)
            .GroupBy(r => r.RepositoryId).Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(r => r.LogicalBytes) }).ToListAsync(ct);
        var chains = await db.ChainPlacements.GroupBy(p => p.ExtentId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        foreach (var repository in repositories.Where(r => r.Kind != RepositoryKind.ScaleOut))
        {
            (repository.State, repository.TotalBytes, repository.FreeBytes) = RepositoryVolumes.Probe(repository, volumes);

            // On object storage: the space it takes there (against its quota), while it is open.
            if (repository.Kind == RepositoryKind.ObjectStore && manager.TryGetOpen(repository.Id) is { } openStore)
            {
                var space = openStore.GetStorageStats();
                (repository.State, repository.TotalBytes, repository.FreeBytes) = (RepositoryState.Online, space.TotalBytes, space.FreeBytes == long.MaxValue ? null : space.FreeBytes);
            }

            // With S3 Object Lock: restore points gone from the bucket (deleted outside this server).
            if (manager.Alarm(repository.Id) is { } alarm)
            {
                repository.LastError = alarm;
            }

            // On a proxy: online while its repository connection is up; the space as the proxy last reported it.
            if (repository.HostProxyId is { } proxyId)
            {
                repository.State = manager.ProxyConnected(proxyId) ? RepositoryState.Online : RepositoryState.Offline;

                // Its repository disk not mounted, or shut down after I/O errors: offline, and why.
                if (repository.State == RepositoryState.Online && manager.ProxyDiskProblem(proxyId, repository.Path) is { } problem)
                {
                    (repository.State, repository.LastError) = (RepositoryState.Offline, problem);
                }
                if (manager.TryGetOpen(repository.Id) is { } open && open.GetStorageStats() is { TotalBytes: > 0 } space)
                {
                    (repository.TotalBytes, repository.FreeBytes) = (space.TotalBytes, space.FreeBytes);
                }
            }
        }

        // A scale-out repository adds up its extents: all of them for the size, the active ones for the free space.
        foreach (var scaleOut in repositories.Where(r => r.Kind == RepositoryKind.ScaleOut))
        {
            var extents = repositories.Where(r => r.ScaleOutId == scaleOut.Id).ToList();
            scaleOut.TotalBytes = extents.Sum(e => e.TotalBytes ?? 0);
            scaleOut.FreeBytes = extents.Where(e => e.ExtentState == ExtentState.Active && !e.Maintenance && e.State == RepositoryState.Online).Sum(e => e.FreeBytes ?? 0);
            scaleOut.State = extents.Count > 0 && extents.All(e => e.State == RepositoryState.Online) ? RepositoryState.Online
                : extents.Any(e => e.State == RepositoryState.Online) ? RepositoryState.Error
                : RepositoryState.Offline;
            scaleOut.LastError = extents.Where(e => e.State != RepositoryState.Online).Select(e => $"extent {e.Name} ({e.Path}) is offline").FirstOrDefault();
        }

        return repositories.Select(r =>
        {
            if (r.Kind == RepositoryKind.ScaleOut)
            {
                var members = repositories.Where(e => e.ScaleOutId == r.Id).Select(e => e.Id).ToList();
                return r.ToDto(
                    stats.Where(x => members.Contains(x.Key)).Sum(x => x.Count), stats.Where(x => members.Contains(x.Key)).Sum(x => x.Bytes),
                    chains: chains.Where(c => members.Contains(c.Key)).Sum(c => c.Count), extents: members.Count);
            }

            var s = stats.FirstOrDefault(x => x.Key == r.Id);
            var (format, packSize) = RepositoryVolumes.ReadFormat(r);
            var packing = format == 2 && manager.TryGetOpen(r.Id) is IRepositoryMaintenance { LooseChunksMayExist: true };
            return r.ToDto(s?.Count ?? 0, s?.Bytes ?? 0, format, packSize, packing, chains.FirstOrDefault(c => c.Key == r.Id)?.Count ?? 0);
        }).ToList();
    }

    /// <summary>
    /// Adds restore points and SQL backups found in the repository but missing in the catalog (disaster recovery of the
    /// server). The snapshot fulls of imported restore points are recorded by <see cref="Sql.SqlCatalogBackfill"/>.
    /// </summary>
    internal static async Task<(int Imported, int Elsewhere)> ImportRestorePointsAsync(Guid repositoryId, IBackupRepository repository, AppDbContext db, TimeProvider time, CancellationToken ct)
    {
        // Ids are global: one catalogued in another repository is a copy (a move's, or a copied directory) and is never added twice.
        var known = (await db.RestorePoints.Select(r => r.Id).ToListAsync(ct)).ToHashSet();
        var here = (await db.RestorePoints.Where(r => r.RepositoryId == repositoryId).Select(r => r.Id).ToListAsync(ct)).ToHashSet();
        var imported = 0;
        var elsewhere = 0;
        await foreach (var info in repository.ListRestorePointsAsync(ct))
        {
            if (known.Contains(info.RestorePointId))
            {
                elsewhere += here.Contains(info.RestorePointId) ? 0 : 1;
                continue;
            }

            var job = info.Manifest.Job is { } j ? await db.Jobs.FindAsync([j.Id], ct) : null;
            var entity = new RestorePointEntity
            {
                Id = info.RestorePointId,
                RepositoryId = repositoryId,
                JobId = job?.Id,
                JobName = info.Manifest.Job?.Name ?? info.Manifest.Copy?.CopyJobName ?? "Imported",

                // A copy made by a copy job stays one (of that job, also when the job is gone).
                CopyJobId = info.Manifest.Copy?.CopyJobId,
                CopiedFromId = info.Manifest.Copy?.SourceRestorePointId,
                ConnectionId = await db.Connections.Where(c => c.PlatformId == info.Manifest.Source.PlatformId).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct),
                PlatformId = info.Manifest.Source.PlatformId,
                VmNativeId = info.Manifest.Source.VmId,
                VmName = info.Manifest.Vm.Name,
            };
            VmBackupTask.ApplyManifest(entity, info.Manifest, info.Path);
            db.RestorePoints.Add(entity);
            imported++;
        }

        await db.SaveChangesAsync(ct);

        var knownSqlBackups = (await db.SqlBackups.Select(b => b.Id).ToListAsync(ct)).ToHashSet();
        var sqlHere = (await db.SqlBackups.Where(b => b.RepositoryId == repositoryId).Select(b => b.Id).ToListAsync(ct)).ToHashSet();
        await foreach (var info in repository.ListSqlBackupsAsync(ct))
        {
            if (knownSqlBackups.Contains(info.SqlBackupId))
            {
                elsewhere += sqlHere.Contains(info.SqlBackupId) ? 0 : 1;
                continue;
            }

            await Sql.SqlBackupCatalog.RecordSqlBackupAsync(db, repositoryId, info, time.GetUtcNow(), ct);
            await db.SaveChangesAsync(ct);
            imported++;
        }

        return (imported, elsewhere);
    }

    /// <summary>
    /// Reads the inventory; a failure marks the connection as failed with the message (also right after it was added: it
    /// stays, shows the error and can be rescanned or removed). Returns the error, or null.
    /// </summary>
    /// <summary>A connection for the console; a cluster behind its agent with the agent's state.</summary>
    internal static ConnectionDto WithAgent(HypervisorConnection connection, Clusters.ClusterAgents agents) =>
        connection.Access == ConnectionAccess.Agent
            ? connection.ToDto() with { Agent = agents.Describe(connection.Id) ?? new ConnectionAgentDto(false, null, null, null, null, null, null) }
            : connection.ToDto();

    internal static async Task<string?> TryRefreshInventoryAsync(Guid connectionId, AppDbContext db, ConnectionManager manager, TimeProvider time, CancellationToken ct)
    {
        try
        {
            await RefreshInventoryAsync(connectionId, db, manager, time, ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Status fields only, without the row version: background services touch the same row.
            var name = await db.Connections.Where(c => c.Id == connectionId).Select(c => c.DisplayName).FirstOrDefaultAsync(ct);
            var error = $"Reading the inventory of {name ?? connectionId.ToString()} failed: {ex.Message}";
            await db.Connections.Where(c => c.Id == connectionId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, ConnectionStatus.Error).SetProperty(c => c.LastError, error), ct);
            return error;
        }
    }

    /// <summary>
    /// Brings a cluster's node agent to this server's mover image, when it has one and no session of a cluster runs (its pods
    /// restart, and a read in progress would fail). Best effort: a failure is logged, the rescan still succeeded.
    /// </summary>
    private static async Task UpdateNodeAgentAsync(Guid id, AppDbContext db, ConnectionManager manager, Movers.MoverRegistry images, ILogger logger, CancellationToken ct)
    {
        if (!await db.Connections.AnyAsync(c => c.Id == id && c.Kind == HypervisorKind.Kubernetes, ct)
            || await db.Sessions.AnyAsync(s => s.ObjectKind == RestorePointObjectKinds.KubernetesNamespace && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), ct))
        {
            return;
        }

        try
        {
            await using var cluster = await manager.OpenAsync(id, ct);
            if (cluster is not Backdafuckup.Kubernetes.IKubernetesAgentUpdater updater)
            {
                return;
            }

            var mover = await images.EnsurePushedAsync(null, ct);
            if (await updater.UpdateNodeAgentImageAsync(mover.Image, ct) is { } previous)
            {
                logger.LogInformation("The node agent of connection {Connection} ran {Previous}; its DaemonSet now runs {Image}.", id, previous, mover.Image);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The node agent of connection {Connection} could not be brought to this server's version: {Error}", id, ex.Message);
        }
    }

    /// <summary>The cluster CA as a pin, or null when the PEM is missing, unreadable or not a CA certificate.</summary>
    private static PinnedCertificate? CaPin(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return null;
        }

        try
        {
            using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem.Trim());
            return Backdafuckup.Kubernetes.KubernetesClients.IsAuthority(certificate) ? Backdafuckup.Core.Tls.CertificatePinning.ToPin("cluster CA", certificate) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static async Task RefreshInventoryAsync(Guid connectionId, AppDbContext db, ConnectionManager manager, TimeProvider time, CancellationToken ct)
    {
        await using var session = await manager.OpenAsync(connectionId, ct);
        var inventory = await session.GetInventoryAsync(ct);
        var now = time.GetUtcNow();

        // A cluster added through its agent learns which cluster it is at its first contact.
        var platform = inventory.Platform;
        if (await db.Connections.AnyAsync(c => c.Id == connectionId && c.PlatformId == null, ct) && !string.IsNullOrEmpty(platform.PlatformId))
        {
            var other = await db.Connections.Where(c => c.Id != connectionId && c.PlatformId == platform.PlatformId).Select(c => c.DisplayName).FirstOrDefaultAsync(ct);
            if (other is not null)
            {
                throw new InvalidOperationException($"This cluster ({platform.PlatformName}) is connected already, as '{other}'. Remove one of the two connections.");
            }

            await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.PlatformId, platform.PlatformId)
                .SetProperty(c => c.ProductName, platform.ProductName), ct);
        }

        var existing = await db.Inventory.Where(i => i.ConnectionId == connectionId).ToListAsync(ct);
        db.Inventory.RemoveRange(existing.Where(e => !inventory.Items.Any(i => i.Kind == e.Kind && i.NativeId == e.NativeId)));
        foreach (var item in inventory.Items)
        {
            var entry = existing.FirstOrDefault(e => e.Kind == item.Kind && e.NativeId == item.NativeId);
            if (entry is null)
            {
                entry = new InventoryEntry { ConnectionId = connectionId, Kind = item.Kind, NativeId = item.NativeId, Name = item.Name };
                db.Inventory.Add(entry);
            }

            entry.Name = item.Name;
            entry.ParentNativeId = item.ParentNativeId;
            entry.Properties = new Dictionary<string, string>(item.Properties);
            entry.GuestUuid = item.Kind == InventoryKind.Vm && item.Properties.TryGetValue("biosUuid", out var biosUuid) && biosUuid != item.NativeId ? biosUuid : null;
            entry.RefreshedUtc = now;
        }

        await db.SaveChangesAsync(ct);

        // A cluster's platforms and the product name they give it ("RKE2 · Rancher"), at every scan.
        if (inventory.Platforms is { } detected)
        {
            var list = detected.ToList();
            await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.DetectedPlatforms, list)
                .SetProperty(c => c.ProductName, platform.ProductName), ct);
        }

        // Status fields only, without the row version: background services touch the same row.
        await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.PlatformName, inventory.Platform.PlatformName)
            .SetProperty(c => c.ProductVersion, inventory.Platform.ProductVersion)
            .SetProperty(c => c.Status, ConnectionStatus.Connected)
            .SetProperty(c => c.LastError, (string?)null)
            .SetProperty(c => c.LastConnectedUtc, now), ct);
    }
}
