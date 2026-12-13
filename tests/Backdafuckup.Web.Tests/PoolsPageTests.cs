using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Dom;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// The virtualization page offers only what the user's role allows: adding and removing a pool or vCenter needs an
/// administrator, a rescan an operator (as the server's endpoints do). Anything else is greyed out with the role it needs.
/// </summary>
public sealed class PoolsPageTests : BunitContext
{
    private static readonly Guid PoolId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
    private readonly FakeApi _api = new();

    public PoolsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []),
        };
    }

    [Theory]
    [InlineData(UserRoles.ReadOnly, false, false)]
    [InlineData(UserRoles.RestoreOperator, false, false)]
    [InlineData(UserRoles.Operator, true, false)]
    [InlineData(UserRoles.Administrator, true, true)]
    public void Rescan_and_remove_are_greyed_out_with_the_role_they_need(string role, bool canRescan, bool canRemove)
    {
        TestAuth.SignedIn(Services, role);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab pool", cut.Markup, StringComparison.Ordinal));

        Assert.Equal(canRescan ? null : "Needs the Operator role", NeedsRole(Button(cut, "Rescan")));
        Assert.Equal(canRemove ? null : "Needs the Administrator role", NeedsRole(Button(cut, "Remove")));
        Assert.Equal(canRemove ? null : "Needs the Administrator role", NeedsRole(Button(cut, "Add pool, vCenter or Hyper-V")));

        if (canRescan)
        {
            _api.Answers[$"api/connections/{PoolId}/rescan"] = new { };
            Button(cut, "Rescan").Click();
            cut.WaitForAssertion(() => Assert.Contains($"POST api/connections/{PoolId}/rescan", _api.Requests));
        }
    }

    [Fact]
    public void An_administrator_changes_the_account_which_the_server_signs_in_with_first()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab pool", cut.Markup, StringComparison.Ordinal));
        Button(cut, "Change account").Click();

        // The stored user is filled in; the password is asked for.
        cut.WaitForAssertion(() => Assert.Contains("keeps it only when it reaches this pool", cut.Markup, StringComparison.Ordinal));
        Assert.Contains(cut.FindAll("input"), i => i.GetAttribute("value") == "root");
        Assert.True(Button(cut, "Sign in and save").HasAttribute("disabled"));
        var password = cut.FindAll("label").Single(l => l.TextContent.Trim() == "Password").GetAttribute("for");
        cut.Find($"input[id='{password}']").Input("new-secret");
        _api.Answers[$"api/connections/{PoolId}/account"] = new ConnectionDto(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []);
        Button(cut, "Sign in and save").Click();
        cut.WaitForAssertion(() => Assert.Contains($"PUT api/connections/{PoolId}/account", _api.Requests));
    }

    [Fact]
    public void An_administrator_sees_the_managed_proxy_vms_of_a_vcenter_tests_and_saves_their_settings()
    {
        var vcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c2");
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(vcenterId, "VSphere", "Lab vCenter", "vcenter.corp.example", 443, "vcenter.corp.example", null, "VMware vCenter Server", "7.0.3", "Connected", null, null, "backup@vsphere.local", false, []),
        };
        var placement = new ManagedProxyPlacementDto("domain-c7", "datastore-11", "network-13", new ManagedProxyNetworkDto(true), "group-v3", "resgroup-8");
        var url = $"api/connections/{vcenterId}/managed-proxies";
        _api.Answers[url] = new ManagedProxiesDto(
            new ManagedProxySettingsDto(true, ManagedProxyLifecycleDto.Kept, [placement]),
            [new ManagedProxyVmDto(Guid.NewGuid(), "bdfu-proxy-0c9a71", "ready", true, "domain-c7", "vm-501", null, "debian13-20261209-2687", DateTimeOffset.UtcNow, null, 0, null)],
            new ManagedProxyImageDto("debian13-20261209-2687", "debian-13-genericcloud-amd64-20261209-2687.tar.xz", "https://cloud.example/image.tar.xz", new string('a', 128), false, null,
                "/var/lib/backdafuckup/managed-proxy-images", "The proxy image could not be downloaded from cloud.example:443 (timeout)."));
        _api.Answers[$"api/connections/{vcenterId}/inventory"] = new List<InventoryItemDto>
        {
            new("Host", "host-21", "esx01.corp.example", null, new Dictionary<string, string> { ["cluster"] = "Cluster-A", ["clusterId"] = "domain-c7" }),
            new("Storage", "datastore-11", "ds-shared-01", null, new Dictionary<string, string>()),
            new("Network", "network-13", "VM Network", null, new Dictionary<string, string>()),
            new("Folder", "group-v3", "backdafuckup-test", null, new Dictionary<string, string> { ["path"] = "DC1/backdafuckup-test" }),
            new("ResourcePool", "resgroup-8", "Resources", null, new Dictionary<string, string> { ["path"] = "DC1/Cluster-A/Resources" }),
        };
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();

        // The summary, the proxy VM with its cluster's name, and the image the server does not have yet with the last download's problem.
        cut.WaitForAssertion(() => Assert.Contains("bdfu-proxy-0c9a71", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("keeps it running", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("cluster Cluster-A", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("is not on the server yet", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("(timeout)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("/var/lib/backdafuckup/managed-proxy-images", cut.Markup, StringComparison.Ordinal);

        _api.Answers["api/managed-proxies/image/download"] = new ManagedProxyImageDto("debian13-20261209-2687", "x.tar.xz", "https://cloud.example/x", new string('a', 128), true, 229539284);
        Button(cut, "Download now").Click();
        cut.WaitForAssertion(() => Assert.Contains("on the server (", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("POST api/managed-proxies/image/download", _api.Requests);

        // Edit: the form shows the stored settings; the test names what is missing; saving sends them.
        Button(cut, "Edit managed proxy VMs").Click();
        cut.WaitForAssertion(() => Assert.Contains("Deploy managed proxy VMs when a run needs one", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("ds-shared-01", cut.Markup, StringComparison.Ordinal);
        _api.Answers[$"{url}/test"] = new ManagedProxyTestDto(["The account lacks Datastore.AllocateSpace on datastore ds-shared-01."]);
        Button(cut, "Test").Click();
        cut.WaitForAssertion(() => Assert.Contains("lacks Datastore.AllocateSpace", cut.Markup, StringComparison.Ordinal));

        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => Assert.Contains($"PUT {url}", _api.Requests));
        var saved = JsonSerializer.Deserialize<ManagedProxySettingsDto>(_api.Bodies[$"PUT {url}"], Json)!;
        Assert.Equal((true, ManagedProxyLifecycleDto.Kept, placement), (saved.Enabled, saved.Lifecycle, saved.Placements.Single()));
        cut.WaitForAssertion(() => Assert.Contains("Edit managed proxy VMs", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void An_image_from_the_server_settings_without_an_address_asks_for_the_file_and_offers_no_download()
    {
        var vcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c4");
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(vcenterId, "VSphere", "Lab vCenter", "vcenter.corp.example", 443, "vcenter.corp.example", null, "VMware vCenter Server", "7.0.3", "Connected", null, null, "backup@vsphere.local", false, []),
        };
        _api.Answers[$"api/connections/{vcenterId}/managed-proxies"] = new ManagedProxiesDto(
            new ManagedProxySettingsDto(false, ManagedProxyLifecycleDto.Kept, []),
            [],
            new ManagedProxyImageDto("appl-20261209-2687-3f17092", "bdfu-proxy-appliance-appl-20261209-2687-3f17092.tar.xz", null, new string('b', 128), false, null,
                "/var/lib/backdafuckup/managed-proxy-images", FromSettings: true));
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();

        cut.WaitForAssertion(() => Assert.Contains("from the server's settings is not on the server", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("bdfu-proxy-appliance-appl-20261209-2687-3f17092.tar.xz", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Download now");
    }

    [Fact]
    public void Managed_proxy_vms_are_left_out_for_an_operator()
    {
        var vcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c3");
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(vcenterId, "VSphere", "Lab vCenter", "vcenter.corp.example", 443, "vcenter.corp.example", null, "VMware vCenter Server", "7.0.3", "Connected", null, null, "backup@vsphere.local", false, []),
        };
        TestAuth.SignedIn(Services, UserRoles.Operator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab vCenter", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Managed proxy VMs", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(_api.Requests, r => r.Contains("managed-proxies", StringComparison.Ordinal));
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static IElement Button(IRenderedComponent<Pools> cut, string label) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == label);

    /// <summary>The tooltip of the greyed-out gate around the button, or null when the button is offered as it is.</summary>
    private static string? NeedsRole(IElement button)
    {
        var gate = button.Closest("span.role-gate");
        if (gate is not null)
        {
            Assert.Equal("true", gate.GetAttribute("aria-disabled"));
        }

        return gate?.GetAttribute("title");
    }

    [Fact]
    public void An_inventory_read_before_hosts_carried_their_cluster_is_read_again()
    {
        var vcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c3");
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(vcenterId, "VSphere", "Lab vCenter", "vcenter.corp.example", 443, "vcenter.corp.example", null, "VMware vCenter Server", "7.0.3", "Connected", null, null, "backup@vsphere.local", false, []),
        };
        _api.Answers[$"api/connections/{vcenterId}/managed-proxies"] = new ManagedProxiesDto(
            new ManagedProxySettingsDto(true, ManagedProxyLifecycleDto.Kept, []),
            [new ManagedProxyVmDto(Guid.NewGuid(), "bdfu-proxy-0c9a72", "ready", true, "domain-c7", "vm-502", null, "debian13-20261209-2687", DateTimeOffset.UtcNow, null, 0, null)],
            new ManagedProxyImageDto("debian13-20261209-2687", "x.tar.xz", "https://cloud.example/x", new string('a', 128), true, 229539284));
        _api.Answers[$"api/connections/{vcenterId}/inventory"] = new List<InventoryItemDto>
        {
            new("Host", "host-21", "esx01.corp.example", null, new Dictionary<string, string> { ["cluster"] = "Cluster-A" }),
        };
        _api.Answers[$"api/connections/{vcenterId}/rescan"] = new Dictionary<string, string>();
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();

        cut.WaitForAssertion(() => Assert.Contains($"POST api/connections/{vcenterId}/rescan", _api.Requests));
        cut.WaitForAssertion(() => Assert.Equal(2, _api.Requests.Count(r => r == $"GET api/connections/{vcenterId}/inventory")));
    }

    [Fact]
    public void An_administrator_adds_a_hyperv_cluster_and_the_server_installs_its_host_agents_before_it_connects()
    {
        var credentialId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c5");
        var sessionId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c6");
        _api.Answers["api/credentials"] = new List<WindowsCredentialDto> { new(credentialId, @"CORP\hv-admin", null, DateTimeOffset.UtcNow) };
        _api.Answers["api/agents/install"] = new StartedDto(sessionId);
        _api.Answers[$"api/sessions/{sessionId}"] = new { Session = new { State = "Succeeded" }, Tasks = Array.Empty<object>() };
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab pool", cut.Markup, StringComparison.Ordinal));

        Button(cut, "Add pool, vCenter or Hyper-V").Click();
        cut.WaitForAssertion(() => Button(cut, "Microsoft Hyper-V").Click());
        cut.WaitForAssertion(() => Assert.Contains("Add Hyper-V host or cluster", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain(cut.FindAll("label"), l => l.TextContent.Trim() == "Port");
        var address = cut.FindAll("label").Single(l => l.TextContent.Trim() == "Host or cluster name").GetAttribute("for");
        cut.Find($"input[id='{address}']").Change("hv-cluster01.corp.example");
        Button(cut, "Next").Click();

        // No certificate step: the only Windows account is chosen for installing the host agents.
        cut.WaitForAssertion(() => Assert.Contains("Windows administrator of the hosts", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Trust certificate", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(cut.FindAll("input"), i => i.GetAttribute("value") == @"CORP\hv-admin");
        Button(cut, "Connect and add").Click();

        cut.WaitForAssertion(() => Assert.Contains("POST api/connections", _api.Requests));
        Assert.True(_api.Requests.IndexOf("POST api/agents/install") < _api.Requests.IndexOf($"GET api/sessions/{sessionId}"));
        Assert.True(_api.Requests.IndexOf($"GET api/sessions/{sessionId}") < _api.Requests.IndexOf("POST api/connections"));
        var install = JsonSerializer.Deserialize<InstallAgentsDto>(_api.Bodies["POST api/agents/install"], Json)!;
        Assert.Equal(credentialId, install.CredentialId);
        Assert.Equal(["hv-cluster01.corp.example"], install.HyperVHosts);
        var created = JsonSerializer.Deserialize<CreateConnectionDto>(_api.Bodies["POST api/connections"], Json)!;
        Assert.Equal(("HyperV", "hv-cluster01.corp.example", @"CORP\hv-admin", ""), (created.Kind, created.Address, created.UserName, created.Password));
    }

    [Fact]
    public void A_hyperv_connection_offers_installing_host_agents_instead_of_certificates_and_an_account()
    {
        var hyperVId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c7");
        var credentialId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c8");
        var sessionId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c9");
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(hyperVId, "HyperV", "Lab Hyper-V", "hv-cluster01.corp.example", 443, "hv-cluster01.corp.example", null, "Hyper-V failover cluster", null, "Connected", null, null, @"CORP\hv-admin", false, []),
        };
        _api.Answers["api/credentials"] = new List<WindowsCredentialDto> { new(credentialId, @"CORP\hv-admin", null, DateTimeOffset.UtcNow) };
        _api.Answers["api/agents/install"] = new StartedDto(sessionId);
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Pools>();
        cut.WaitForAssertion(() => Assert.Contains("Lab Hyper-V", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Change account");
        Assert.DoesNotContain("Trusted host certificates", cut.Markup, StringComparison.Ordinal);

        Button(cut, "Install host agents").Click();
        cut.WaitForAssertion(() => Assert.Contains("Install host agents on hv-cluster01.corp.example", cut.Markup, StringComparison.Ordinal));
        Button(cut, "Install").Click();
        cut.WaitForAssertion(() => Assert.Contains("POST api/agents/install", _api.Requests));
        Assert.Equal(["hv-cluster01.corp.example"], JsonSerializer.Deserialize<InstallAgentsDto>(_api.Bodies["POST api/agents/install"], Json)!.HyperVHosts);
        cut.WaitForAssertion(() => Assert.EndsWith($"/sessions/{sessionId}", Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri, StringComparison.Ordinal));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        /// <summary>The body of the last request per "METHOD path".</summary>
        public Dictionary<string, string> Bodies { get; } = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
                if (body is not null)
                {
                    Bodies[$"{request.Method} {path}"] = body;
                }
            }

            return Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
