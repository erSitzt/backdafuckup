using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// The instant recovery page: a start from a vSphere restore point (a new name, NICs disconnected, the host chosen), the
/// running list with a typed confirmation for Stop and a Migrate to production storage, and a clear word when it is off.
/// </summary>
public sealed class InstantRecoveryPageTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a1f31e-0000-7000-8000-000000000001");
    private static readonly Guid VcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000a1");
    private static readonly Guid SessionId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
    private readonly FakeApi _api = new();

    public InstantRecoveryPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
        _api.Connections = [new(VcenterId, "VSphere", "Lab vCenter", "vcenter.corp.example", 443, null, null, null, null, "Connected", null, null, "backup", false, [])];
        _api.Inventory =
        [
            Item("Vm", "5003ab12-original", "app-template", new() { ["folder"] = "group-v1001" }),
            Item("Folder", "group-v1001", "backdafuckup-test", new() { ["path"] = "DC/vm/backdafuckup-test" }),
            Item("Host", "host-31", "esx01.corp.example"),
            Item("Host", "host-32", "esx02.corp.example"),
            Item("Storage", "datastore-12", "alletra-ds1", new() { ["type"] = "VMFS" }),
            Item("Storage", "datastore-90", "bdfu-ir-1a2b3c4d", new() { ["type"] = "NFS" }),
            Item("Network", "network-101", "VM Network"),
        ];
        _api.Point = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Template backup", VcenterId, "5003ab12-original", "app-template", DateTimeOffset.Parse("2026-11-19T08:53:00Z"), "Full", "Available",
            100L << 30, 70L << 30,
            [new RestorePointDiskDto("scsi0:0", "Hard disk 1", 100L << 30, "datastore-12", "alletra-ds1", "Full", null, 0, 0)],
            [new RestorePointNicDto("4000", "00:50:56:aa:bb:01", "network-101", "VM Network")],
            2, 8L << 30, "efi");
    }

    [Fact]
    public void A_start_from_a_restore_point_needs_a_host_and_sends_the_new_name_with_nics_disconnected()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("Run app-template now", cut.Markup, StringComparison.Ordinal));

        // Two hosts: one has to be chosen; the NICs start disconnected, the name says what it is.
        Assert.Contains("Choose the ESXi host that runs the VM.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("The NICs start disconnected (new MAC addresses)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("app-template (instant)", cut.FindAll("input").Select(i => i.GetAttribute("value")));
        Assert.True(StartButton(cut).HasAttribute("disabled"));

        var host = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label == "ESXi host");
        cut.InvokeAsync(() => host.Instance.ValueChanged.InvokeAsync("host-32"));
        cut.WaitForAssertion(() => Assert.False(StartButton(cut).HasAttribute("disabled")));
        Assert.Contains("<b>app-template (instant)</b> starts on esx02.corp.example", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("esx02.corp.example mounts the datastore from 192.0.2.10 with its VMkernel address(es) 192.0.2.22, 198.51.100.22", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("on TCP/UDP 111 (portmapper), TCP 2049 (NFS) and TCP/UDP 20048 (MOUNT)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains($"GET api/instant-recoveries/host", _api.Calls);
        StartButton(cut).Click();

        cut.WaitForAssertion(() => Assert.NotNull(_api.Started));
        var body = _api.Started!.RootElement;
        Assert.Equal(VcenterId.ToString(), body.GetProperty("connectionId").GetString());
        Assert.Equal("host-32", body.GetProperty("hostId").GetString());
        Assert.Equal("group-v1001", body.GetProperty("folderId").GetString());
        Assert.False(body.GetProperty("connectNics").GetBoolean());
        var vm = Assert.Single(body.GetProperty("vms").EnumerateArray());
        Assert.Equal(PointId.ToString(), vm.GetProperty("restorePointId").GetString());
        Assert.Equal("app-template (instant)", vm.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, vm.GetProperty("networkMap").ValueKind);
        cut.WaitForAssertion(() => Assert.EndsWith($"/sessions/{SessionId}", Services.GetRequiredService<NavigationManager>().Uri, StringComparison.Ordinal));
    }

    [Fact]
    public void Stop_needs_the_vm_name_typed_and_migrate_offers_production_datastores_only()
    {
        _api.Recoveries = [Running()];
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("bdfu-ir-1a2b3c4d", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("app-template, restore point of", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(Fmt.Bytes(12L << 30), cut.Markup, StringComparison.Ordinal);

        // Stop: what the VM wrote is lost, so its name has to be typed.
        cut.Find("button[aria-label='Stop the instant recovery']").Click();
        cut.WaitForAssertion(() => Assert.Contains("What the VM wrote since it started is lost", cut.Markup, StringComparison.Ordinal));
        Assert.True(Button(cut, "Stop").HasAttribute("disabled"));
        cut.FindAll("input").Last().Input("app-template");
        Assert.True(Button(cut, "Stop").HasAttribute("disabled"));
        cut.FindAll("input").Last().Input("app-template (instant)");
        cut.WaitForAssertion(() => Assert.False(Button(cut, "Stop").HasAttribute("disabled")));
        Button(cut, "Stop").Click();
        cut.WaitForAssertion(() => Assert.Contains($"POST api/instant-recoveries/{SessionId}/stop", _api.Calls));

        // Migrate: the instant recovery's own datastores are not offered; thin by default.
        cut.Find("button[aria-label='Migrate to production storage']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Migrate app-template (instant) to production storage", cut.Markup, StringComparison.Ordinal));
        var datastore = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label == "Datastore");
        Assert.DoesNotContain("bdfu-ir-", string.Join(" ", datastore.FindComponents<MudSelectItem<string>>().Select(i => i.Instance.Value)), StringComparison.Ordinal);
        cut.InvokeAsync(() => datastore.Instance.ValueChanged.InvokeAsync("datastore-12"));
        cut.WaitForAssertion(() => Assert.False(Button(cut, "Migrate").HasAttribute("disabled")));
        Button(cut, "Migrate").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Migrated));
        Assert.Equal("datastore-12", _api.Migrated!.RootElement.GetProperty("datastoreId").GetString());
        Assert.True(_api.Migrated.RootElement.GetProperty("thin").GetBoolean());
    }

    [Fact]
    public void A_write_limit_below_the_vms_memory_is_refused_when_the_host_has_no_swap_datastore()
    {
        _api.Inventory[0] = Item("Vm", "5003ab12-original", "app-template", new() { ["folder"] = "group-v1001", ["host"] = "esx02.corp.example" });
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("It has no swap datastore of its own, so the VM's swap file", cut.Markup, StringComparison.Ordinal));
        Assert.False(StartButton(cut).HasAttribute("disabled"));

        var limit = cut.FindComponents<MudNumericField<int?>>().Single();
        cut.InvokeAsync(() => limit.Instance.ValueChanged.InvokeAsync(4));
        cut.WaitForAssertion(() => Assert.Contains("Raise the write limit to at least 9 GiB", cut.Markup, StringComparison.Ordinal));
        Assert.True(StartButton(cut).HasAttribute("disabled"));
    }

    [Fact]
    public void The_host_the_original_runs_on_is_chosen_by_its_name()
    {
        _api.Inventory[0] = Item("Vm", "5003ab12-original", "app-template", new() { ["folder"] = "group-v1001", ["host"] = "esx02.corp.example" });
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("<b>app-template (instant)</b> starts on esx02.corp.example", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Choose the ESXi host", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_vsphere_vm_with_saved_uefi_variables_and_a_vtpm_runs_with_them_but_without_its_vtpm()
    {
        _api.Point = _api.Point! with
        {
            FirmwareState = new RestorePointFirmwareStateDto(true, "vmware-nvram", 270_840, false, true, null),
        };
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("Run app-template now", cut.Markup, StringComparison.Ordinal));

        var text = Regex.Replace(cut.Markup, @"\s+", " ");
        var facts = $"1 disk(s), {Fmt.Bytes(100L << 30)} · UEFI variables: saved ({Fmt.Bytes(270_840)}) · vTPM: yes.";
        Assert.Contains(facts, text, StringComparison.Ordinal);
        Assert.Contains("The instant recovery VM has none.", text, StringComparison.Ordinal);
        var bitLocker = "BitLocker may then ask for its recovery key at the first start: have it at hand.";
        Assert.Contains(bitLocker, text, StringComparison.Ordinal);
        Assert.DoesNotContain("default Secure Boot keys", text, StringComparison.Ordinal);
    }

    [Fact]
    public void When_instant_recovery_is_off_the_page_says_how_to_switch_it_on_and_nothing_starts()
    {
        _api.Server = _api.Server with { Enabled = false, Listening = false };
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("Instant recovery is off on this backup server for vSphere and XCP-ng.", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("TCP/UDP 111, TCP 2049 and TCP/UDP 20048", cut.Markup, StringComparison.Ordinal);
        Assert.True(StartButton(cut).HasAttribute("disabled"));
    }

    [Fact]
    public void On_hyperv_the_host_and_a_storage_for_the_overlays_are_chosen_without_nfs()
    {
        HyperVSetup();
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/instant-recovery?point={PointId}");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("<b>app-template (instant)</b> starts on HV01 from pass-through disks", cut.Markup, StringComparison.Ordinal));

        // No NFS: the switch for vSphere and XCP-ng does not hold it up, and no host check runs; the cluster's volume is the default.
        Assert.DoesNotContain("GET api/instant-recoveries/host", _api.Calls);
        Assert.Contains("The NICs start without a virtual switch", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindComponents<MudNumericField<int?>>());
        var storage = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label == "Storage for what the VM writes");
        Assert.Equal("Volume1 (csv)", storage.Find("input").GetAttribute("value"));
        Assert.Equal([@"C:\ClusterStorage\Volume1", @"HV01|D:\"], storage.FindComponents<MudSelectItem<string>>().Select(i => i.Instance.Value));
        Assert.False(StartButton(cut).HasAttribute("disabled"));

        cut.InvokeAsync(() => storage.Instance.ValueChanged.InvokeAsync(@"HV01|D:\"));
        StartButton(cut).Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Started));
        var body = _api.Started!.RootElement;
        Assert.Equal("HV01", body.GetProperty("hostId").GetString());
        Assert.Equal(@"HV01|D:\", body.GetProperty("storageId").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("folderId").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("overlayLimitBytes").ValueKind);
    }

    [Fact]
    public void A_hyperv_instant_recovery_migrates_to_the_clusters_volume_or_one_of_its_hosts_own()
    {
        var hyperV = HyperVSetup();
        _api.Recoveries = [Running() with { ConnectionId = hyperV, ConnectionName = "Lab Hyper-V", HostId = "HV01", HostName = "HV01", RemoteHost = @"D:\bdfu-ir-1a2b3c4d" }];
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains(@"D:\bdfu-ir-1a2b3c4d", cut.Markup, StringComparison.Ordinal));
        cut.Find("button[aria-label='Migrate to production storage']").Click();
        cut.WaitForAssertion(() => Assert.Contains("The host agent copies the VM's disks into VHDX files", cut.Markup, StringComparison.Ordinal));
        var target = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label == "Storage");
        Assert.Equal([@"C:\ClusterStorage\Volume1", @"HV01|D:\"], target.FindComponents<MudSelectItem<string>>().Select(i => i.Instance.Value));
        Assert.DoesNotContain(cut.FindComponents<MudSelect<string>>(), s => s.Instance.Label == "Host");
        cut.InvokeAsync(() => target.Instance.ValueChanged.InvokeAsync(@"C:\ClusterStorage\Volume1"));
        cut.WaitForAssertion(() => Assert.False(Button(cut, "Migrate").HasAttribute("disabled")));
        Button(cut, "Migrate").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Migrated));
        Assert.Equal(@"C:\ClusterStorage\Volume1", _api.Migrated!.RootElement.GetProperty("datastoreId").GetString());
        Assert.Equal(JsonValueKind.Null, _api.Migrated.RootElement.GetProperty("hostId").ValueKind);
    }

    /// <summary>A Hyper-V cluster of two hosts with a shared volume and a volume of each host; NFS off. The connection's id.</summary>
    private Guid HyperVSetup()
    {
        var hyperV = Guid.Parse("01a1f31e-0000-7000-8000-0000000000a2");
        _api.Server = _api.Server with { Enabled = false, Listening = false };
        _api.Connections = [new(hyperV, "HyperV", "Lab Hyper-V", "hvc.lab.example", 0, null, null, null, null, "Connected", null, null, "LAB\\backup", false, [])];
        _api.Inventory =
        [
            Item("Vm", "7c1d2e3f-original", "app-template", new() { ["host"] = "HV01" }),
            Item("Host", "HV01", "HV01"),
            Item("Host", "HV02", "HV02"),
            Item("Storage", @"C:\ClusterStorage\Volume1", "Volume1", new() { ["type"] = "csv", ["freeBytes"] = "100" }),
            Item("Storage", @"HV01|D:\", "D: on HV01", new() { ["type"] = "volume", ["host"] = "HV01", ["freeBytes"] = "900" }),
            Item("Storage", @"HV02|E:\", "E: on HV02", new() { ["type"] = "volume", ["host"] = "HV02", ["freeBytes"] = "900" }),
            Item("Network", "LAN", "LAN", new() { ["type"] = "vswitch" }),
        ];
        _api.Point = _api.Point! with { ConnectionId = hyperV, VmNativeId = "7c1d2e3f-original", Nics = [new RestorePointNicDto("nic0", "00:15:5d:aa:bb:01", "LAN", "LAN")] };
        return hyperV;
    }

    private IRenderedComponent<IComponent> RenderPage() => Render(builder =>
    {
        builder.OpenComponent<MudPopoverProvider>(0);
        builder.CloseComponent();
        builder.OpenComponent<MudSnackbarProvider>(1);
        builder.CloseComponent();
        builder.OpenComponent<InstantRecovery>(2);
        builder.CloseComponent();
    });

    private static AngleSharp.Dom.IElement StartButton(IRenderedComponent<IComponent> cut) => Button(cut, "Start instant recovery");

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<IComponent> cut, string text) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private static InstantRecoveryDto Running() => new(
        SessionId, "Running", VcenterId, "Lab vCenter", "host-31", "esx01.corp.example", "bdfu-ir-1a2b3c4d", "192.0.2.10", "/bdfu/1a2b3c4d",
        DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow, null, 12L << 30, null,
        [new InstantRecoveryVmDto(PointId, "app-template (instant)", "vm-801", "app-template", DateTimeOffset.Parse("2026-11-19T08:53:00Z"))], null);

    private static InventoryItemDto Item(string kind, string id, string name, Dictionary<string, string>? properties = null) =>
        new(kind, id, name, null, properties ?? []);

    /// <summary>The API as the page asks it.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        public InstantRecoveryServerDto Server { get; set; } = new(true, true, "0.0.0.0", null, 111, 2049, 20048, "own", null, 0, 4, 8);

        public List<InstantRecoveryDto> Recoveries { get; set; } = [];

        public RestorePointDto? Point { get; set; }

        public List<ConnectionDto> Connections { get; set; } = [];

        public List<InventoryItemDto> Inventory { get; set; } = [];

        public List<string> Calls { get; } = [];

        public JsonDocument? Started { get; private set; }

        public JsonDocument? Migrated { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Calls)
            {
                Calls.Add($"{request.Method} {path}");
            }

            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content is null ? null : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                switch (path)
                {
                    case "api/instant-recoveries":
                        Started = body;
                        return Json(new StartedDto(SessionId));
                    case var p when p.EndsWith("/migrate", StringComparison.Ordinal):
                        Migrated = body;
                        return new HttpResponseMessage(HttpStatusCode.Accepted);
                    default:
                        return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
            }

            object? result = path switch
            {
                "api/instant-recoveries/server" => Server,
                "api/instant-recoveries" => Recoveries,
                "api/connections" => Connections,
                _ when path == $"api/restore-points/{PointId}" => Point,
                "api/instant-recoveries/host" => new InstantRecoveryHostDto(
                    "host-32", "esx02.corp.example", ["192.0.2.22", "198.51.100.22"], 1, 8, "192.0.2.10", 2049, 20048, 111, []),
                _ when path.StartsWith("api/connections/", StringComparison.Ordinal) && path.EndsWith("/inventory", StringComparison.Ordinal) => Inventory,
                _ => null,
            };
            return result is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(result);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, value.GetType()) };
    }
}
