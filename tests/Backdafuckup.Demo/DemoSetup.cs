using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Api;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Demo;

/// <summary>Sets the demo company up as an administrator would: through the API, against the fakes.</summary>
internal static class DemoSetup
{
    public static async Task RunAsync(DemoInstance demo, CancellationToken ct)
    {
        ShapePool(demo);
        DemoSources.ShapeVsphere(demo.Vsphere);
        DemoSources.ShapeHyperV(demo.HyperV);
        DemoSources.ShapeKubernetes(demo.Cluster);
        using var api = await SignInAsync(demo, ct);
        await Ok(api.PutAsJsonAsync("api/help/tour", new HelpTourStateDto(true), ct));

        var windows = await Read<WindowsCredentialDto>(api.PostAsJsonAsync("api/credentials", new SaveWindowsCredentialDto($@"CORP\svc-backup", DemoCompany.Password, "Guest processing on Windows servers"), ct));
        await Read<LinuxCredentialDto>(api.PostAsJsonAsync("api/credentials/linux", new SaveLinuxCredentialDto("backup", null, null, null, null, "File restore into Linux servers") with { Password = DemoCompany.Password }, ct));
        var sql = await Read<SqlCredentialDto>(api.PostAsJsonAsync("api/credentials/sql", new SaveSqlCredentialDto("svc-sql-backup", DemoCompany.Password, "SQL Server log backups"), ct));

        var pool = await Read<ConnectionDto>(api.PostAsJsonAsync("api/connections", new CreateConnectionDto
        {
            DisplayName = "Production",
            Address = $"xcp-01.{DemoCompany.Domain}",
            UserName = "root",
            Password = demo.Pool.Password,
        }, ct));

        var vcenter = await Read<ConnectionDto>(api.PostAsJsonAsync("api/connections", new CreateConnectionDto
        {
            Kind = "VSphere",
            DisplayName = "vcenter-01",
            Address = $"vcenter.{DemoCompany.Domain}",
            UserName = demo.Vsphere.Vcenter.UserName,
            Password = demo.Vsphere.Vcenter.Password,
        }, ct));
        // The Hyper-V cluster: its host agents are installed (the server would push them over SMB with this account) and
        // connected before the cluster is added.
        var hostAdmin = await Read<WindowsCredentialDto>(api.PostAsJsonAsync("api/credentials", new SaveWindowsCredentialDto($@"CORP\svc-hyperv", DemoCompany.Password, "Administrator on the Hyper-V hosts: installs the host agents"), ct));
        await Ok(api.PutAsJsonAsync("api/agents/settings", new AgentSettingsUpdateDto($"https://backup01.{DemoCompany.Domain}/"), ct));
        await demo.HyperV.StartHostAgentsAsync(demo, api, ct);
        var hyperV = await Read<ConnectionDto>(api.PostAsJsonAsync("api/connections", new CreateConnectionDto
        {
            Kind = "HyperV",
            DisplayName = DemoCompany.HyperVCluster.ToLowerInvariant(),
            Address = DemoHyperVCluster.Fqdn,
            UserName = hostAdmin.UserName,
            Password = string.Empty,
        }, ct));
        var cluster = await Read<ConnectionDto>(api.PostAsJsonAsync("api/connections", new CreateConnectionDto
        {
            Kind = "Kubernetes",
            DisplayName = "k8s-prod",
            Address = $"k8s-prod.{DemoCompany.Domain}",
            Port = 6443,
            UserName = "backdafuckup",
            Password = DemoCompany.Password,
            CaCertificatePem = ClusterCa(),
        }, ct));
        var connections = new Dictionary<DemoPlatform, ConnectionDto>
        {
            [DemoPlatform.XenServer] = pool, [DemoPlatform.VSphere] = vcenter, [DemoPlatform.Kubernetes] = cluster, [DemoPlatform.HyperV] = hyperV,
        };

        var primaryPath = Directory.CreateDirectory(Path.Combine(demo.Root, "repositories", "primary")).FullName;
        demo.Volumes.Set(primaryPath, 64 * DemoCompany.TiB, 27 * DemoCompany.TiB);
        var primary = await Read<RepositoryDto>(api.PostAsJsonAsync("api/repositories", new CreateRepositoryDto { Name = "Primary", Path = primaryPath }, ct));

        var jobIds = new List<Guid>();
        foreach (var job in DemoCompany.Jobs.All)
        {
            var source = connections[job.Platform];
            var inventory = await api.GetFromJsonAsync<List<InventoryItemDto>>($"api/connections/{source.Id}/inventory", ct) ?? [];
            var names = job.Platform switch
            {
                DemoPlatform.VSphere => DemoCompany.VsphereVms.Where(v => v.Job == job.Name).Select(v => v.Name),
                DemoPlatform.HyperV => DemoCompany.HyperVVms.Where(v => v.Job == job.Name).Select(v => v.Name),
                DemoPlatform.Kubernetes => DemoCompany.Namespaces.Where(n => n.Job == job.Name).Select(n => n.Name),
                _ => DemoCompany.Vms.Where(v => v.Job == job.Name).Select(v => v.Name),
            };
            var kind = job.Platform == DemoPlatform.Kubernetes ? "Namespace" : "Vm";
            var objects = names.Select(n => new JobObjectDto(inventory.Single(i => i.Kind == kind && i.Name == n).NativeId, n)).ToList();
            var created = await Read<JsonObject>(api.PostAsJsonAsync("api/jobs", new SaveJobDto
            {
                Name = job.Name,
                Description = job.Description,
                ConnectionId = source.Id,
                RepositoryId = primary.Id,
                RetentionPoints = 14,
                RetentionWeekly = job.Weekly,
                RetentionMonthly = job.Monthly,
                Schedule = new ScheduleDto("Daily", job.Time, [], DemoCompany.TimeZone),
                Objects = objects,
                GuestProcessing = job.GuestProcessing,
                GuestCredentialId = job.GuestProcessing ? windows.Id : null,
                GuestProcessingMode = job.Sql ? GuestProcessingModes.SqlSnapshot : GuestProcessingModes.Vss,
                SqlCredentialId = job.Sql ? sql.Id : null,
                SqlBackup = job.Sql ? new SqlBackupSettingsDto(Enabled: true, LogIntervalMinutes: 15) : null,
            }, ct));
            jobIds.Add(Guid.Parse((string)created["id"]!));
        }

        await DemoTape.SetUpAsync(demo, api, jobIds, ct);

        foreach (var user in DemoCompany.Users)
        {
            await Ok(api.PostAsJsonAsync("api/users", new CreateUserDto(user.UserName, user.DisplayName, DemoCompany.Password, user.Role), ct));
        }

        // Roles on groups: the database team publishes SQL databases, the helpdesk restores the web servers.
        var sqlServers = await Read<ObjectGroupDto>(api.PostAsJsonAsync("api/object-groups", new SaveObjectGroupDto(
            "SQL servers", "The SQL Server VMs and their instances.", [], [new ObjectGroupRuleDto(ObjectGroupRuleKinds.XenTag, "sql")]), ct));
        var webServers = await Read<ObjectGroupDto>(api.PostAsJsonAsync("api/object-groups", new SaveObjectGroupDto(
            "Web servers", "The shop's web servers.", [], [new ObjectGroupRuleDto(ObjectGroupRuleKinds.XenTag, "web")]), ct));
        var accounts = await api.GetFromJsonAsync<List<UserDto>>("api/users", ct) ?? [];
        await Ok(api.PutAsJsonAsync($"api/users/{accounts.Single(u => u.UserName == "j.novak").Id}/scoped-roles",
            new List<ScopedRoleDto> { new(UserRoles.SqlPublisher, sqlServers.Id) }, ct));
        await Ok(api.PutAsJsonAsync($"api/users/{accounts.Single(u => u.UserName == "helpdesk").Id}/scoped-roles",
            new List<ScopedRoleDto> { new(UserRoles.RestoreOperator, webServers.Id) }, ct));

        await DemoHistory.WriteAsync(demo, ct);
        await DemoSql.WriteAsync(demo, ct);
        await DemoOffsite.WriteAsync(demo, ct);
        await DemoTape.WriteAsync(demo, ct);

        // The administrator saved the key ring long ago: getting started is complete.
        await Ok(api.PutAsJsonAsync("api/help/getting-started", new GettingStartedUpdateDto(Step: "key", Marked: true), ct));
    }

    /// <summary>Names the fake pool's objects like the demo company's and adds its hosts and VMs.</summary>
    private static void ShapePool(DemoInstance demo)
    {
        var pool = demo.Pool;
        var domain = DemoCompany.Domain;
        pool.Update("pool", pool.Refs("pool")[0], p => p["name_label"] = "Production");
        pool.Update("host", pool.HostRef, h =>
        {
            h["name_label"] = DemoCompany.Hosts[0];
            h["address"] = $"{DemoCompany.Hosts[0]}.{domain}";
        });
        var hosts = new List<string> { pool.HostRef };
        foreach (var name in DemoCompany.Hosts.Skip(1))
        {
            var host = pool.AddHost(name);
            pool.Update("host", host, h => h["address"] = $"{name}.{domain}");
            hosts.Add(host);
        }

        pool.Update("SR", pool.SrRef, sr =>
        {
            sr["name_label"] = "san-gold-01";
            sr["type"] = "lvmoiscsi";
            sr["shared"] = true;
            sr["physical_size"] = 24 * DemoCompany.TiB;
            sr["physical_utilisation"] = 15 * DemoCompany.TiB;
        });
        pool.Update("SR", pool.SecondSrRef, sr =>
        {
            sr["name_label"] = "nfs-bulk-01";
            sr["physical_size"] = 40 * DemoCompany.TiB;
            sr["physical_utilisation"] = 21 * DemoCompany.TiB;
        });
        pool.Update("network", pool.NetworkRef, n => n["name_label"] = "Server LAN");
        pool.Update("network", pool.SecondNetworkRef, n =>
        {
            n["name_label"] = "Backup VLAN";
            n["purpose"] = new JsonArray("nbd");
        });

        foreach (var vm in DemoCompany.Vms)
        {
            // Small disks in memory; the size they report is the VM's (nothing reads them: the history is written).
            var (vmUuid, disks) = pool.AddVm(vm.Name, vm.DiskGiB.Select(_ => 1L << 20).ToArray());
            var vmRef = pool.Ref("VM", vmUuid);
            for (var i = 0; i < disks.Count; i++)
            {
                var size = vm.DiskGiB[i] * DemoCompany.GiB;
                var name = vm.Windows ? $"{vm.Name} {(char)('C' + i)}:" : $"{vm.Name} disk {i}";
                pool.Update("VDI", pool.Ref("VDI", disks[i]), d =>
                {
                    d["virtual_size"] = size;
                    d["name_label"] = name;
                    d["cbt_enabled"] = true;
                    d["SR"] = vm.DiskGiB[i] >= 1024 ? pool.SecondSrRef : pool.SrRef;
                });
            }

            var metrics = vm.PoweredOff ? "OpaqueRef:NULL" : pool.AddRecord("VM_guest_metrics", new JsonObject
            {
                ["os_version"] = new JsonObject { ["name"] = vm.Os },
                ["networks"] = new JsonObject { ["0/ip"] = vm.Address, ["0/ipv4/0"] = vm.Address },
            });
            pool.Update("VM", vmRef, v =>
            {
                v["VCPUs_max"] = vm.VCpus;
                v["memory_static_max"] = vm.MemoryGiB * DemoCompany.GiB;
                v["resident_on"] = vm.PoweredOff ? "OpaqueRef:NULL" : hosts[vm.Host];
                v["power_state"] = vm.PoweredOff ? "Halted" : "Running";
                v["name_description"] = string.Empty;
                v["tags"] = new JsonArray(vm.Tags.Split(',').Select(t => (JsonNode)t).ToArray());
                v["guest_metrics"] = metrics;
            });
        }
    }

    /// <summary>The certificate of the cluster's CA, which the connection pins.</summary>
    private static string ClusterCa()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=k8s-prod-server-ca", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-400), DateTimeOffset.UtcNow.AddYears(5));
        return ca.ExportCertificatePem();
    }

    private static async Task<HttpClient> SignInAsync(DemoInstance demo, CancellationToken ct)
    {
        // The sign-in cookie is marked Secure; a browser sends it to http://localhost, HttpClient does not. So the cookie
        // goes along by hand.
        var api = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(demo.Url + "/") };
        api.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        var token = demo.Services.GetRequiredService<SetupTokenService>().EnsureToken();
        await Ok(api.PostAsJsonAsync("api/setup", new SetupRequestDto(token, DemoCompany.AdminUser, DemoCompany.Password), ct));
        using var login = await api.PostAsJsonAsync("api/auth/login", new LoginRequestDto(DemoCompany.AdminUser, DemoCompany.Password), ct);
        login.EnsureSuccessStatusCode();
        var cookies = login.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(c => c.Split(';')[0]) : [];
        api.DefaultRequestHeaders.Add("Cookie", string.Join("; ", cookies));
        return api;
    }

    public static async Task Ok(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    public static async Task<T> Read<T>(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
