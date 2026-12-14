using System.Net;
using System.Net.Http.Json;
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
/// The restore wizard for a vSphere restore point: only vCenters as targets, names instead of ids, what the original
/// location means, and no "Next" while something would make the restore fail.
/// </summary>
public sealed class RestoreWizardTests : BunitContext
{
    private static readonly Guid PointId = Guid.Parse("01a1f31e-0000-7000-8000-000000000001");
    private static readonly Guid VcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000a1");
    private static readonly Guid OtherVcenterId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000a2");
    private static readonly Guid PoolId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000b1");
    private readonly FakeApi _api = new();

    public RestoreWizardTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
        _api.Connections = [Connection(VcenterId, "VSphere", "Lab vCenter"), Connection(OtherVcenterId, "VSphere", "DR vCenter"), Connection(PoolId, "XenServer", "Lab pool")];
        _api.Inventory[VcenterId] =
        [
            Item("Vm", "5003ab12-original", "app-template", new() { ["folder"] = "group-v1001", ["resourcePool"] = "resgroup-1002" }),
            Item("Folder", "group-v1001", "backdafuckup-test", new() { ["path"] = "DC/vm/backdafuckup-test" }),
            Item("ResourcePool", "resgroup-1002", "backdafuckup-test", new() { ["path"] = "Cluster/backdafuckup-test" }),
            Item("Host", "host-31", "esx01.corp.example"),
            Item("Storage", "datastore-12", "alletra-ds1", new() { ["type"] = "VMFS" }),
            Item("Network", "network-101", "VM Network"),
        ];
        _api.Inventory[OtherVcenterId] =
        [
            Item("Storage", "datastore-77", "dr-ds1", new() { ["type"] = "VMFS" }),
            Item("Network", "network-9", "Isolated"),
        ];
    }

    [Fact]
    public void A_vsphere_vm_that_still_exists_needs_replace_rollback_or_a_new_location()
    {
        var cut = RenderWizard();
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));

        // The default is a new location: a new name, the original untouched.
        Assert.Contains("A new VM, by default named <b>app-template_restored</b>", cut.Markup, StringComparison.Ordinal);
        Assert.False(NextButton(cut).HasAttribute("disabled"));

        // The original location: says where and that the VM still exists, and does not go on until that is decided.
        cut.FindAll("input[type=radio]")[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("The VM comes back as <b>app-template</b> in Lab vCenter", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("in its original folder and resource pool, its disks on their original datastores", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("(alletra-ds1).", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("<b>The VM still exists there.</b>", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("app-template still exists in Lab vCenter: tick 'Replace the existing VM', use quick rollback, or restore to a new location.", cut.Markup, StringComparison.Ordinal);
        Assert.True(NextButton(cut).HasAttribute("disabled"));

        cut.FindAll("input[type=checkbox]").Last().Change(true);
        cut.WaitForAssertion(() => Assert.False(NextButton(cut).HasAttribute("disabled")));
    }

    [Fact]
    public async Task A_hyperv_vm_is_rolled_back_under_a_safety_checkpoint()
    {
        var hostId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
        _api.Connections.Add(Connection(hostId, "HyperV", "Lab Hyper-V"));
        _api.Inventory[hostId] = [Item("Vm", "9a1c0e52-original", "app-hv"), Item("Storage", "csv-1", "C:\\ClusterStorage\\Volume1")];
        var cut = RenderWizard(p => p with { ConnectionId = hostId, VmNativeId = "9a1c0e52-original", VmName = "app-hv", Disks = [p.Disks[0] with { StorageId = "csv-1", StorageName = "Volume1" }] });
        cut.WaitForAssertion(() => Assert.Contains("app-hv", cut.Markup, StringComparison.Ordinal));
        cut.FindAll("input[type=radio]")[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("app-hv still exists in Lab Hyper-V: tick 'Replace the existing VM', use quick rollback, or restore to a new location.", cut.Markup, StringComparison.Ordinal));

        cut.FindAll("label").First(l => l.TextContent.Contains("Quick rollback", StringComparison.Ordinal)).QuerySelector("input[type=checkbox]")!.Change(true);
        cut.WaitForAssertion(() => Assert.Contains("The VM is shut down and a safety checkpoint taken;", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("Keep the safety checkpoint instead of removing it", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("The existing VM keeps its name and identity; only its disks are written back.", cut.Markup, StringComparison.Ordinal);
        Assert.False(NextButton(cut).HasAttribute("disabled"));
        for (var step = 0; step < 3; step++)
        {
            cut.WaitForAssertion(() => Assert.False(NextButton(cut).HasAttribute("disabled")));
            NextButton(cut).Click();
        }

        cut.WaitForAssertion(() => Assert.Contains("under a safety checkpoint", cut.Markup, StringComparison.Ordinal));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restore").Click());
        cut.WaitForAssertion(() => Assert.NotNull(_api.Posted));
        Assert.Equal((RestoreModeDto.OriginalLocation, true, false), (_api.Posted!.Mode, _api.Posted.QuickRollback, _api.Posted.KeepSafetySnapshot));
    }

    [Fact]
    public void Disks_the_restore_point_lacks_are_created_empty_or_left_out_as_chosen()
    {
        var cut = RenderWizard(p => p with { LeftOutDisks = [new RestorePointLeftOutDiskDto("scsi0:1", "Hard disk 2", 50L << 30, false, "Job")] });
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));
        NextButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains("Disks not in the restore point", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("left out by the job)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("They are created empty", cut.Markup, StringComparison.Ordinal);
        cut.FindAll("input[type=checkbox]").Single(i => i.Closest("label")?.TextContent.Contains("Leave out disks that are not in the backup", StringComparison.Ordinal) == true).Change(true);
        cut.WaitForAssertion(() => Assert.Contains("The restored VM has no such disks.", cut.Markup, StringComparison.Ordinal));

        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Was on VM Network", cut.Markup, StringComparison.Ordinal));
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Hard disk 2: left out", cut.Markup, StringComparison.Ordinal));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restore").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Posted));
        Assert.True(_api.Posted!.LeaveOutDisksNotBackedUp);
    }

    [Fact]
    public void Targets_are_vcenters_only_and_every_choice_shows_its_name()
    {
        var cut = RenderWizard();
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));
        NextButton(cut).Click();

        // The target shows names, not ids: the vCenter, the original folder, resource pool and datastore.
        cut.WaitForAssertion(() => Assert.Contains("Only vCenters: a VM goes back to the kind of platform it was backed up from.", cut.Markup, StringComparison.Ordinal));
        var values = cut.FindAll("input").Select(i => i.GetAttribute("value")).ToList();
        Assert.Contains("Lab vCenter", values);
        Assert.Contains("DC/vm/backdafuckup-test", values);
        Assert.Contains("Cluster/backdafuckup-test", values);
        Assert.Contains("alletra-ds1 (VMFS)", values);
        Assert.DoesNotContain(values, v => v is not null && (v.StartsWith("datastore-", StringComparison.Ordinal) || v.StartsWith("group-", StringComparison.Ordinal) || Guid.TryParse(v, out _)));
        Assert.Contains(", was on alletra-ds1.", cut.Markup, StringComparison.Ordinal);

        // The network step: the NIC's network by its name.
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Was on VM Network, MAC address 00:50:56:aa:bb:01.", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("VM Network", cut.FindAll("input").Select(i => i.GetAttribute("value")));
        Assert.DoesNotContain("network-101", cut.FindAll("input").Select(i => i.GetAttribute("value")));
    }

    [Fact]
    public async Task Another_vcenter_without_the_datastore_or_network_asks_for_them_before_going_on()
    {
        var cut = RenderWizard();
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Lab vCenter", cut.FindAll("input").Select(i => i.GetAttribute("value"))));

        // Choose the other vCenter: the original datastore is not there, so one has to be chosen.
        var wizard = cut.FindComponent<RestoreWizard>();
        var select = cut.FindComponents<MudSelect<Guid>>().Single();
        await cut.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(OtherVcenterId));
        cut.WaitForAssertion(() => Assert.Contains("Choose a datastore for Hard disk 1.", cut.Markup, StringComparison.Ordinal));
        Assert.True(NextButton(cut).HasAttribute("disabled"));
        Assert.NotNull(wizard);
    }

    [Fact]
    public async Task A_computer_comes_back_as_a_new_vm_with_its_hardware_and_without_network_by_default()
    {
        _api.Point = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Office PCs", Guid.NewGuid(), "computer-0193aa", "PC-07", DateTimeOffset.Parse("2026-11-22T08:53:00Z"), "Full", "Available",
            100L << 30, 70L << 30,
            [new RestorePointDiskDto("disk0", "#0 NVMe Samsung 980", 512L << 30, null, null, "Full", null, 0, 0)],
            [new RestorePointNicDto("0", "00:11:22:33:44:55", string.Empty, "Ethernet")],
            8, 16L << 30, "uefi") { ObjectKind = RestorePointObjectKinds.Computer };
        var cut = Render(builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<RestoreWizard>(1);
            builder.AddAttribute(2, nameof(RestoreWizard.Id), PointId);
            builder.CloseComponent();
        });

        // The hardware: the computer's CPUs and memory, a controller Windows has drivers for, the boot fixup on.
        cut.WaitForAssertion(() => Assert.Contains("Restore Computer as VM", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("A physical computer comes back as a new VM in an XCP-ng pool, a vCenter or on Hyper-V (P2V)", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Restore to the original location", cut.Markup, StringComparison.Ordinal);
        var values = cut.FindAll("input").Select(i => i.GetAttribute("value")).ToList();
        Assert.Contains("8", values);
        Assert.Contains("16", values);
        Assert.Contains("Adapt Windows to boot on the VM's disk controller", cut.Markup, StringComparison.Ordinal);

        // Pools, vCenters and Hyper-V are all targets; the disk and the NIC need a place there.
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Target pool, vCenter or Hyper-V", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("PC-07-vm", cut.FindAll("input").Select(i => i.GetAttribute("value")));
        Assert.Contains("a disk of the computer", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Lab vCenter", cut.FindAll("input").Select(i => i.GetAttribute("value")));
        cut.WaitForAssertion(() => Assert.Contains("Choose a datastore for #0 NVMe Samsung 980.", cut.Markup, StringComparison.Ordinal));
        var disk = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label!.StartsWith("#0 NVMe", StringComparison.Ordinal));
        await cut.InvokeAsync(() => disk.Instance.ValueChanged.InvokeAsync("datastore-12"));
        cut.WaitForAssertion(() => Assert.False(NextButton(cut).HasAttribute("disabled")));
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("Connect the network at the first start", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Generate new MAC addresses", cut.Markup, StringComparison.Ordinal);
        var nic = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label!.StartsWith("NIC 0", StringComparison.Ordinal));
        await cut.InvokeAsync(() => nic.Instance.ValueChanged.InvokeAsync("network-101"));
        cut.WaitForAssertion(() => Assert.False(NextButton(cut).HasAttribute("disabled")));
        NextButton(cut).Click();

        cut.WaitForAssertion(() => Assert.Contains("8 CPUs · 16 GiB · uefi · controller auto, NIC auto", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("Windows starts the drivers of virtual disk controllers", cut.Markup, StringComparison.Ordinal);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restore").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.Posted));
        var posted = _api.Posted!;
        Assert.Equal((RestoreModeDto.AlternateLocation, VcenterId, "PC-07-vm", false), (posted.Mode, posted.TargetConnectionId, posted.VmName, posted.ConnectNics));
        Assert.Equal(("datastore-12", "network-101"), (posted.DiskStorage["disk0"], posted.NetworkMap["0"]));
        Assert.Equal((8, 16L << 30, "auto", "auto", true), (posted.Machine!.Cpus, posted.Machine.MemoryBytes, posted.Machine.Controller, posted.Machine.NicModel, posted.Machine.ApplyBootFixups));
    }

    [Fact]
    public async Task A_restore_operator_on_a_group_restores_a_vm_of_it_into_the_vcenter_it_came_from_only()
    {
        TestAuth.SignedIn(Services, UserRoles.None, new Dictionary<string, string> { ["5003ab12-original"] = UserRoles.RestoreOperator }, UserRoles.RestoreOperator);
        var cut = RenderWizard();
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("span.role-gate"));
        NextButton(cut).Click();
        cut.WaitForAssertion(() => Assert.Contains("With a role on an object group, a VM goes back into the vCenter it was backed up from", cut.Markup, StringComparison.Ordinal));

        var select = cut.FindComponents<MudSelect<Guid>>().Single();
        await cut.InvokeAsync(select.Instance.OpenMenu);
        cut.WaitForAssertion(() => Assert.Equal([VcenterId], cut.FindComponents<MudSelectItem<Guid>>().Select(i => i.Instance.Value).Distinct()));
    }

    [Fact]
    public void A_computer_as_a_vm_needs_the_global_role_even_with_it_on_a_group()
    {
        TestAuth.SignedIn(Services, UserRoles.None, new Dictionary<string, string> { ["computer-0193aa"] = UserRoles.RestoreOperator }, UserRoles.RestoreOperator);
        _api.Point = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Office PCs", Guid.NewGuid(), "computer-0193aa", "PC-07", DateTimeOffset.Parse("2026-11-22T08:53:00Z"), "Full", "Available",
            100L << 30, 70L << 30, [new RestorePointDiskDto("disk0", "#0 NVMe", 512L << 30, null, null, "Full", null, 0, 0)], [], 8, 16L << 30, "uefi")
        { ObjectKind = RestorePointObjectKinds.Computer };
        var cut = Render(builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<RestoreWizard>(1);
            builder.AddAttribute(2, nameof(RestoreWizard.Id), PointId);
            builder.CloseComponent();
        });

        cut.WaitForAssertion(() => Assert.Contains("Restoring a computer as a VM needs the global role Restore operator", cut.Markup, StringComparison.Ordinal));
        // The instant recovery link is greyed out with the reason as well.
        Assert.Equal(RoleNeeds.ComputerAsVmText, cut.Find("span.role-gate").GetAttribute("title"));
    }

    [Fact]
    public void A_vsphere_restore_point_names_its_saved_uefi_variables_and_vtpm_and_when_the_vtpm_keeps_its_contents()
    {
        var cut = RenderWizard(p => p with
        {
            FirmwareState = new RestorePointFirmwareStateDto(true, "vmware-nvram", 299_008, true, true, "kp-native"),
        });
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));

        var text = Text(cut);
        Shows(text, $"RAM · efi · UEFI variables: saved encrypted ({Fmt.Bytes(299_008)}) · "
                    + "vTPM: yes, key provider kp-native");
        Shows(text, "It keeps its contents only if key provider kp-native still has the VM's key; "
                    + "otherwise it comes back empty or not at all.");
        Shows(text, "BitLocker may then ask for its recovery key at the first start: have it at hand.");
        Shows(text, "/help/restore-vm#secure-boot-uefi-variables-and-vtpm");
        Assert.DoesNotContain("default Secure Boot keys", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_vsphere_restore_point_without_uefi_variables_says_the_vm_starts_with_the_default_keys()
    {
        var cut = RenderWizard(p => p with
        {
            FirmwareState = new RestorePointFirmwareStateDto(false, null, 0, false, false, null),
        });
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));

        var text = Text(cut);
        Shows(text, "RAM · efi · UEFI variables: not saved");
        Shows(text, "of the VM, so it starts with the target's default Secure Boot keys and boot entries.");
        Shows(text, "If its boot manager needs a certificate those keys lack, Secure Boot is turned off, "
                    + "and the session log says why.");
        Assert.DoesNotContain("vTPM", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_xcpng_restore_point_does_not_claim_missing_uefi_variables_and_says_tpm_contents_are_not_backed_up()
    {
        var cut = RenderWizard(p => p with
        {
            ConnectionId = PoolId,
            Firmware = "uefi",
            FirmwareState = new RestorePointFirmwareStateDto(false, null, 0, false, true, null),
        });
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));

        // Older XCP-ng restore points carry their UEFI variables in the VM's metadata without recording it.
        var text = Text(cut);
        Assert.DoesNotContain("not saved", text, StringComparison.Ordinal);
        Assert.DoesNotContain("default Secure Boot keys", text, StringComparison.Ordinal);
        Assert.DoesNotContain("key provider", text, StringComparison.Ordinal);
        Shows(text, "RAM · uefi · vTPM: yes");
        Shows(text, "Its contents are not part of the backup.");
    }

    [Fact]
    public void A_hyperv_restore_point_with_a_vtpm_names_the_key_protector_guardian()
    {
        var hostId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
        _api.Connections.Add(Connection(hostId, "HyperV", "Lab Hyper-V"));
        _api.Inventory[hostId] = [Item("Storage", "csv-1", "C:\\ClusterStorage\\Volume1")];
        var cut = RenderWizard(p => p with
        {
            ConnectionId = hostId,
            VmNativeId = "9a1c0e52-original",
            VmName = "app-hv",
            Firmware = "uefi",
            FirmwareState = new RestorePointFirmwareStateDto(true, "hyperv-vmgs", 4L << 20, false, true, null),
        });
        cut.WaitForAssertion(() => Assert.Contains("app-hv", cut.Markup, StringComparison.Ordinal));

        var text = Text(cut);
        Shows(text, $"RAM · uefi · UEFI variables: saved ({Fmt.Bytes(4L << 20)}) · vTPM: yes");
        Shows(text, "It keeps its contents only on a host that holds the original's key protector guardian; "
                    + "elsewhere it comes back empty or not at all.");
    }

    [Theory]
    [InlineData("bios", true)]
    [InlineData("efi", false)]
    public void A_bios_vm_and_details_without_a_firmware_state_show_no_firmware_facts(string firmware, bool withState)
    {
        // Without a state: a copy on tape, whose details do not have it.
        var cut = RenderWizard(p => p with
        {
            Firmware = firmware,
            FirmwareState = withState ? new RestorePointFirmwareStateDto(false, null, 0, false, false, null) : null,
        });
        cut.WaitForAssertion(() => Assert.Contains("app-template", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("UEFI variables", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Secure Boot", cut.Markup, StringComparison.Ordinal);
    }

    /// <summary>The markup with every run of white space as one blank, as the browser shows it.</summary>
    private static string Text(IRenderedComponent<IComponent> cut) => Regex.Replace(cut.Markup, @"\s+", " ");

    private static void Shows(string text, string expected) =>
        Assert.Contains(expected, text, StringComparison.Ordinal);

    private IRenderedComponent<IComponent> RenderWizard(Func<RestorePointDto, RestorePointDto>? change = null)
    {
        _api.Point = new RestorePointDto(
            PointId, Guid.NewGuid(), Guid.NewGuid(), "Template backup", VcenterId, "5003ab12-original", "app-template", DateTimeOffset.Parse("2026-11-19T08:53:00Z"), "Full", "Available",
            100L << 30, 70L << 30,
            [new RestorePointDiskDto("scsi0:0", "Hard disk 1", 100L << 30, "datastore-12", "alletra-ds1", "Full", null, 0, 0)],
            [new RestorePointNicDto("4000", "00:50:56:aa:bb:01", "network-101", "VM Network")],
            2, 8L << 30, "efi");
        _api.Point = change?.Invoke(_api.Point) ?? _api.Point;
        return Render(builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<RestoreWizard>(1);
            builder.AddAttribute(2, nameof(RestoreWizard.Id), PointId);
            builder.CloseComponent();
        });
    }

    private static AngleSharp.Dom.IElement NextButton(IRenderedComponent<IComponent> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Next");

    private static ConnectionDto Connection(Guid id, string kind, string name) =>
        new(id, kind, name, $"{name.ToLowerInvariant().Replace(' ', '-')}.corp.example", 443, null, null, null, null, "Connected", null, null, "backup", false, []);

    private static InventoryItemDto Item(string kind, string id, string name, Dictionary<string, string>? properties = null) =>
        new(kind, id, name, null, properties ?? []);

    /// <summary>The API as the wizard asks it.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        public RestorePointDto? Point { get; set; }

        public List<ConnectionDto> Connections { get; set; } = [];

        public Dictionary<Guid, List<InventoryItemDto>> Inventory { get; } = [];

        public RestoreRequestDto? Posted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method == HttpMethod.Post && path == "api/restores")
            {
                Posted = await request.Content!.ReadFromJsonAsync<RestoreRequestDto>(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new StartedDto(Guid.NewGuid())) };
            }

            object? body = path switch
            {
                _ when path == $"api/restore-points/{PointId}" => Point,
                "api/connections" => Connections,
                _ when path.StartsWith("api/connections/", StringComparison.Ordinal) && path.EndsWith("/inventory", StringComparison.Ordinal) =>
                    Inventory.GetValueOrDefault(Guid.Parse(path.Split('/')[2])) ?? [],
                _ => null,
            };
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) };
        }
    }
}
