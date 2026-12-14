using System.Net;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Tls;
using Backdafuckup.Testing.Vim;

namespace Backdafuckup.VSphere.Tests;

/// <summary>
/// Managed proxy VMs on vSphere (spec 2026-12-10-1653) against the fake vCenter: the template made once from the image
/// (CreateVM, descriptor and flat disk by datastore HTTP PUT, attach, mark as template), thin clones with the seed CD and
/// the proxy's mark, the seed's removal, and removal only of what carries our mark.
/// </summary>
public sealed class VSphereManagedProxyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-mp-vsphere-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeVsphereLab _lab;
    private readonly ListLog _log = new();
    private readonly TestImage _image = new("debian13-test", 1 << 20);

    public VSphereManagedProxyTests()
    {
        _lab = new FakeVsphereLab(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task The_first_proxy_makes_the_template_and_the_second_only_clones_it()
    {
        await using var session = await OpenAsync();
        var first = await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-aaaaaa"), _image, _log, Ct);
        var puts = _lab.FolderPuts;
        Assert.Equal(3, puts); // descriptor, flat disk, seed

        var template = _lab.FindVm(VSphereManagedProxies.TemplateName(_image.Version, _lab.Datastore.Value))!.Value;
        Assert.Equal("true", _lab.Vcenter.Get(template, "config.template")!.Value);
        Assert.Equal("poweredOff", _lab.Vcenter.Get(template, "runtime.powerState")!.Value);
        Assert.Equal(_image.Content, _lab.DiskContent(template, 0));
        Assert.Contains(VSphereManagedProxies.TemplateKey, _lab.Vcenter.Get(template, "config.extraConfig")!.ToString(), StringComparison.Ordinal);

        var vm = ("VirtualMachine", first.VmId);
        Assert.Equal("poweredOn", _lab.Vcenter.Get(vm, "runtime.powerState")!.Value);
        Assert.Equal("4", _lab.Vcenter.Get(vm, "config.hardware.numCPU")!.Value);
        Assert.Equal(8L << 30, _lab.VmDiskSizes(vm).Single().Capacity);
        var extra = _lab.Vcenter.Get(vm, "config.extraConfig")!.ToString();
        Assert.Contains(VSphereManagedProxies.ProxyKey, extra, StringComparison.Ordinal);
        Assert.DoesNotContain(VSphereManagedProxies.TemplateKey, extra, StringComparison.Ordinal);
        Assert.Contains("disk.EnableUUID", extra, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], _lab.CdromImage(vm));
        Assert.Contains(_lab.Events, e => e.Contains("thin", StringComparison.Ordinal));

        var second = await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-bbbbbb"), _image, _log, Ct);
        Assert.Equal(puts + 1, _lab.FolderPuts); // only the seed
        Assert.NotEqual(first.VmId, second.VmId);
        Assert.Single(_lab.Events, e => e.StartsWith("template ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Finishing_takes_the_seed_out_of_the_vm_and_off_the_datastore()
    {
        await using var session = await OpenAsync();
        var vm = await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-cccccc"), _image, _log, Ct);
        Assert.NotNull(vm.SeedFile);

        await session.FinishManagedProxyAsync(vm, _log, Ct);
        Assert.Null(_lab.CdromImage(("VirtualMachine", vm.VmId)));
        Assert.Contains(vm.SeedFile, _lab.DeletedDatastoreFiles);
        Assert.DoesNotContain(vm.SeedFile!, _lab.DatastoreFiles.Keys);
    }

    [Fact]
    public async Task A_locked_cdrom_door_is_answered_with_yes_so_the_seed_still_comes_out()
    {
        // Linux locks the door while a medium is in; vCenter then asks before disconnecting, and the reconfiguration waits.
        _lab.CdromDoorLocked = true;
        await using var session = await OpenAsync();
        var vm = await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-eeeeee"), _image, _log, Ct);

        await session.FinishManagedProxyAsync(vm, _log, Ct);

        Assert.Contains("cdrom-locked bdfu-proxy-eeeeee", _lab.Events);
        Assert.Contains("answer bdfu-proxy-eeeeee Yes", _lab.Events);
        Assert.Null(_lab.CdromImage(("VirtualMachine", vm.VmId)));
        Assert.Contains(vm.SeedFile, _lab.DeletedDatastoreFiles);
        Assert.Contains(_log.Lines, l => l.Contains("had locked its CD-ROM door; answered vCenter's question with Yes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removal_touches_only_vms_with_our_mark_and_takes_an_attached_seed_along()
    {
        await using var session = await OpenAsync();
        var proxyId = Guid.NewGuid();
        var vm = await session.DeployManagedProxyAsync(Deployment(proxyId, "bdfu-proxy-dddddd"), _image, _log, Ct);

        // Another proxy's id, a template id for a clone, and a VM without any mark are refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RemoveManagedProxyAsync(vm.VmId, Guid.NewGuid(), _log, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RemoveManagedProxyAsync(vm.VmId, Guid.Empty, _log, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RemoveManagedProxyAsync(_lab.ProxyVm.Value, proxyId, _log, Ct));
        Assert.True(_lab.Vcenter.Exists(_lab.ProxyVm));

        var found = await session.FindManagedProxiesAsync(Ct);
        Assert.Contains(found, f => f.VmId == vm.VmId && f.ProxyId == proxyId && !f.IsTemplate);
        var template = Assert.Single(found, f => f.IsTemplate);
        Assert.Equal((Guid.Empty, _image.Version, _lab.Datastore.Value), (template.ProxyId, template.ImageVersion, template.DatastoreId));

        await session.RemoveManagedProxyAsync(vm.VmId, proxyId, _log, Ct);
        Assert.False(_lab.Vcenter.Exists(("VirtualMachine", vm.VmId)));
        Assert.Contains(vm.SeedFile, _lab.DeletedDatastoreFiles);

        // Gone already: fine.
        await session.RemoveManagedProxyAsync(vm.VmId, proxyId, _log, Ct);
        await session.RemoveManagedProxyAsync(template.VmId, Guid.Empty, _log, Ct);
        Assert.False(_lab.Vcenter.Exists(("VirtualMachine", template.VmId)));
    }

    [Fact]
    public async Task A_failed_clone_leaves_no_seed_behind()
    {
        await using var session = await OpenAsync();
        _lab.CloneFails = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-eeeeee"), _image, _log, Ct));
        Assert.Contains("could not clone proxy VM bdfu-proxy-eeeeee", error.Message, StringComparison.Ordinal);
        Assert.Contains("Cluster-A", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_lab.DatastoreFiles.Keys, f => f.Contains("bdfu-seed-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_seed_left_before_its_clone_is_found_next_to_the_template_by_the_proxys_id()
    {
        await using var session = await OpenAsync();
        var first = await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-hhhhhh"), _image, _log, Ct);
        await session.FinishManagedProxyAsync(first, _log, Ct);

        // The server stopped after uploading the seed of another proxy, before its clone.
        var stopped = Guid.NewGuid();
        var left = first.SeedFile![..(first.SeedFile!.LastIndexOf('/') + 1)] + VSphereManagedProxies.SeedName(stopped);
        _lab.DatastoreFiles[left] = [1, 2, 3];

        await session.RemoveManagedProxySeedAsync(stopped, _log, Ct);
        Assert.DoesNotContain(left, _lab.DatastoreFiles.Keys);
        Assert.Contains(_log.Lines, l => l == $"Deleted the seed {left} that an unfinished deployment left.");

        _log.Lines.Clear();
        await session.RemoveManagedProxySeedAsync(stopped, _log, Ct);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task An_incomplete_template_is_made_again()
    {
        await using var session = await OpenAsync();
        await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-ffffff"), _image, _log, Ct);
        var template = _lab.FindVm(VSphereManagedProxies.TemplateName(_image.Version, _lab.Datastore.Value))!.Value;
        _lab.Vcenter.Set(template, "config.template", Val.Bool(false));

        await session.DeployManagedProxyAsync(Deployment(Guid.NewGuid(), "bdfu-proxy-gggggg"), _image, _log, Ct);
        Assert.False(_lab.Vcenter.Exists(template));
        Assert.Contains(_log.Lines, l => l.Contains("left incomplete", StringComparison.Ordinal));
        Assert.Equal(2, _lab.Events.Count(e => e.StartsWith("template ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_check_names_wrong_placements_and_missing_privileges()
    {
        await using var session = await OpenAsync();
        Assert.Empty(await session.CheckManagedProxiesAsync(Config(Placement()), Ct));

        _lab.MissingPrivileges.Add($"{_lab.TestFolder.Value}:VirtualMachine.Provisioning.Clone");
        _lab.MissingPrivileges.Add($"{_lab.Datastore.Value}:Datastore.AllocateSpace");
        var problems = await session.CheckManagedProxiesAsync(Config(Placement()), Ct);
        Assert.Contains(problems, p => p.Contains("VirtualMachine.Provisioning.Clone on VM folder backdafuckup-test", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Datastore.AllocateSpace on datastore ds-shared-01", StringComparison.Ordinal));

        var other = _lab.Vcenter.AddNetwork("Isolated");
        problems = await session.CheckManagedProxiesAsync(Config(Placement() with { NetworkId = other.Value, DatastoreId = "datastore-404" }), Ct);
        Assert.Contains(problems, p => p.Contains("datastore datastore-404 does not exist", StringComparison.Ordinal));
        problems = await session.CheckManagedProxiesAsync(Config(Placement() with { NetworkId = other.Value }), Ct);
        Assert.Contains(problems, p => p.Contains("network Isolated is not available on its hosts", StringComparison.Ordinal));
    }

    private ManagedProxyPlacement Placement() =>
        new(_lab.Cluster.Value, _lab.Datastore.Value, _lab.Network.Value, new ManagedProxyNetwork(true), _lab.TestFolder.Value, _lab.ResourcePool.Value);

    private static ManagedProxyConfig Config(ManagedProxyPlacement placement) => new(true, ManagedProxyLifecycle.Kept, [placement]);

    private ManagedProxyDeployment Deployment(Guid proxyId, string name) => new(proxyId, name, Placement(), 4, 2048, 8, [1, 2, 3]);

    private async Task<VSphereHypervisorSession> OpenAsync()
    {
        var provider = new VSphereProvider(new VSphereOptions(), _ => _lab.Vcenter.CreateHandler());
        var settings = new ConnectionSettings(Guid.NewGuid(), HypervisorKind.VSphere, "vcenter.corp.example", 443, new NetworkCredential(_lab.Vcenter.UserName, _lab.Vcenter.Password),
            TlsTrustMode.Pinned, [], new Dictionary<string, string>());
        return (VSphereHypervisorSession)await provider.OpenAsync(settings, Ct);
    }

    private sealed class TestImage(string version, int length) : IManagedProxyImage
    {
        public byte[] Content { get; } = [.. Enumerable.Range(0, length).Select(i => (byte)(i % 251))];

        public string Version => version;

        public long Length => Content.Length;

        public Task<Stream> OpenAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new MemoryStream(Content, writable: false));
    }

    private sealed class ListLog : IOperationLog
    {
        public List<string> Lines { get; } = [];

        public void Write(LogSeverity severity, string message, string? key = null)
        {
            lock (Lines)
            {
                Lines.Add(message);
            }
        }
    }
}
