using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Proxy;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Testing.HyperV;

namespace Backdafuckup.HyperV.Tests;

/// <summary>
/// A Hyper-V VM's guest state between its host and the server (spec 2026-12-14-1553, D, spike H6): read from a recovery
/// checkpoint in pieces that fit the agent protocol, checked against the hash the host read, and written back through a
/// staging folder into a new VM or imported as one. The host agent's module runs against the fake host, every command
/// and answer as the protocol's JSON.
/// </summary>
public sealed class HyperVGuestStateTransferTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Directory.CreateTempSubdirectory("hv-guest-state-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_checkpoints_guest_state_is_read_in_pieces_below_the_message_limit_and_must_match_the_hash_the_host_read()
    {
        var host = new FakeHyperVHost("HV01", Path.Combine(_folder, "hv01"));
        var vm = host.AddVm("app01", 1 << 20);
        vm.GuestState = Bytes(4 << 20, 1);
        vm.EnableTpm();
        var (session, agents) = await OpenAsync(host);
        await using var _ = session;
        var snapshotId = await CheckpointAsync(session, agents, vm);

        var state = await HyperVGuestStateTransfer.CaptureAsync(session, agents[0], snapshotId, Ct);

        Assert.Equal(vm.GuestState, state.Content);
        var name = snapshotId["Microsoft:".Length..];
        Assert.Equal((VmFirmwareKinds.HyperVVmgs, $"{name}.vmgs", true), (state.Kind, state.ContentName, state.HasVtpm));
        Assert.Equal([$"{name}.vmcx", $"{name}.vmrs"], state.Files!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(vm.RuntimeState, state.Files[$"{name}.vmrs"]);
        Assert.Equal(vm.EndorsementKey, JsonSerializer.Deserialize<FakeVmConfiguration>(state.Files[$"{name}.vmcx"])!.EndorsementKey);
        // 4 MiB in pieces of 512 KiB: no message near the 1 MiB the agent protocol takes.
        Assert.Equal(8, agents.Commands.Count(c => c.Op == HyperVOps.ReadFile && c.Path!.EndsWith(".vmgs", StringComparison.Ordinal)));
        Assert.InRange(agents.Largest, 512 * 1024, ProxyAgentProtocol.MaxMessage * 3 / 4);

        // A file that changes between the host's hash and the last piece is not taken.
        agents.AfterAnswer = command =>
        {
            if (command is { Op: HyperVOps.ReadFile, Offset: 0 } && command.Path!.EndsWith(".vmgs", StringComparison.Ordinal))
            {
                using var file = new FileStream(command.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                file.Position = 3 << 20;
                file.WriteByte(0x42);
            }
        };
        var changed = await Assert.ThrowsAsync<InvalidDataException>(() => HyperVGuestStateTransfer.CaptureAsync(session, agents[0], snapshotId, Ct));
        Assert.Contains("changed while it was read", changed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_vms_guest_state_is_replaced_from_a_staging_folder_that_goes_away_and_a_started_vm_keeps_its_own()
    {
        var host = new FakeHyperVHost("HV01", Path.Combine(_folder, "hv01"));
        var (session, agents) = await OpenAsync(host);
        await using var _ = session;
        var content = Bytes((1 << 20) + 17, 2);
        var state = new VmFirmwareState { Kind = VmFirmwareKinds.HyperVVmgs, Content = content, ContentName = "6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21.vmgs" };
        var restore = Path.Combine(_folder, "restore", "app01");
        Directory.CreateDirectory(restore);

        var plain = await DefineAsync(session, agents, restore, "app01");
        await HyperVGuestStateTransfer.RestoreAsync(session, agents[0], plain, restore, state, newKeyProtector: false, Ct);

        Assert.Equal(content, host.Vm(plain).GuestState);
        Assert.False(host.Vm(plain).Tpm);
        Assert.Empty(Directory.EnumerateDirectories(restore));
        var written = agents.Commands.Where(c => c.Op == HyperVOps.WriteFile).ToList();
        Assert.Equal([0L, 512 * 1024, 1024 * 1024], written.Select(c => c.Offset!.Value));
        Assert.All(written, c => Assert.Matches(@"[\\/]backdafuckup-guest-state-[0-9a-f]{12}[\\/]Virtual Machines[\\/]6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21\.vmgs$", c.Path!));

        // A source with a vTPM where its contents cannot come back: a new key protector of this host, a new vTPM.
        var fresh = await DefineAsync(session, agents, restore, "app01-tpm");
        await HyperVGuestStateTransfer.RestoreAsync(session, agents[0], fresh, restore, state with { HasVtpm = true }, newKeyProtector: true, Ct);
        Assert.Equal((true, host.LocalGuardian), (host.Vm(fresh).Tpm, host.Vm(fresh).KeyProtector));
        Assert.Contains($"restore-guest-state {fresh} new-key-protector", host.Calls);

        // A VM that ran once keeps its own: the agent refuses, and nothing stays staged.
        var started = await DefineAsync(session, agents, restore, "app01-started");
        await session.RunAsync(agents[0], new HyperVCommand { Op = HyperVOps.SetState, VmId = started, State = HyperVStates.Start }, Ct);
        await session.RunAsync(agents[0], new HyperVCommand { Op = HyperVOps.SetState, VmId = started, State = HyperVStates.TurnOff }, Ct);
        var own = host.Vm(started).GuestState;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => HyperVGuestStateTransfer.RestoreAsync(session, agents[0], started, restore, state, false, Ct));
        Assert.Contains("only before its first start", refused.Message, StringComparison.Ordinal);
        Assert.Equal(own, host.Vm(started).GuestState);
        Assert.Empty(Directory.EnumerateDirectories(restore));
    }

    [Fact]
    public async Task An_import_keeps_the_vtpm_on_a_host_that_holds_the_originals_guardian_and_is_refused_on_one_that_does_not()
    {
        var source = new FakeHyperVHost("HV01", Path.Combine(_folder, "hv01"));
        var target = new FakeHyperVHost("HV02", Path.Combine(_folder, "hv02"));
        var vm = source.AddVm("app01", 1 << 20);
        vm.EnableTpm();
        var (session, agents) = await OpenAsync(source, target);
        await using var _ = session;
        var state = await HyperVGuestStateTransfer.CaptureAsync(session, agents[0], await CheckpointAsync(session, agents, vm), Ct);
        var restore = Path.Combine(_folder, "restore", "app01");
        Directory.CreateDirectory(restore);
        var definition = new HyperVVmDefinition("app01 (restored)", restore, 2, 2, 4L << 30, true, null, [], [new HyperVNicDefinition("Network Adapter", null, "LAN", null, Guid.NewGuid().ToString("D"))], false, null);

        // HV02 cannot unwrap HV01's key protector: the test start says so, and no VM is left.
        var refused = await HyperVGuestStateTransfer.ImportAsync(session, agents[1], state, definition, Ct);
        Assert.Null(refused.VmId);
        Assert.Contains(FakeHyperVHost.UnwrapRefusal, refused.Refused, StringComparison.Ordinal);
        Assert.Empty((await session.RunAsync(agents[1], new HyperVCommand { Op = HyperVOps.Inventory }, Ct)).Vms ?? []);
        Assert.Empty(Directory.EnumerateDirectories(restore));

        // Given HV01's guardian, HV02 imports it with a new id: the same vTPM (endorsement key) and UEFI variables.
        target.Guardians.Add(source.LocalGuardian);
        var imported = await HyperVGuestStateTransfer.ImportAsync(session, agents[1], state, definition, Ct);
        var copy = target.Vm(imported.VmId!);
        Assert.NotEqual(vm.Id, copy.Id);
        Assert.Equal(("app01 (restored)", true, true), (copy.Name, copy.Imported, copy.Tpm));
        Assert.Equal((vm.EndorsementKey, vm.KeyProtector), (copy.EndorsementKey, copy.KeyProtector));
        Assert.Equal(vm.GuestState, copy.GuestState);
        Assert.Equal(["Network Adapter"], copy.Nics.Select(n => n.Name));
        Assert.Empty(Directory.EnumerateDirectories(restore));
        await session.RunAsync(agents[1], new HyperVCommand { Op = HyperVOps.SetState, VmId = copy.Id, State = HyperVStates.Start }, Ct);
        Assert.Equal("running", copy.State);
    }

    [Fact]
    public async Task A_backup_keeps_a_generation_2_vms_guest_state_and_a_failed_read_a_generation_1_vm_or_an_older_agent_leave_it_without()
    {
        var host = new FakeHyperVHost("HV01", Path.Combine(_folder, "hv01"));
        var vm = host.AddVm("app01", 1 << 20);
        vm.EnableTpm();
        var (session, agents) = await OpenAsync(host);
        await using var _ = session;

        var (saved, savedLog) = await BackUpAsync(session, vm);
        Assert.Equal(new VmFirmwareSummary(VmFirmwareKinds.HyperVVmgs, vm.GuestState.Length, false, true, null), saved.Vm.FirmwareState);
        Assert.True(saved.Vm.HasVtpm);
        var firmware = JsonSerializer.Deserialize<HyperVVmConfig>(saved.Metadata.Content)!.FirmwareState!;
        Assert.Equal(vm.GuestState, firmware.Content);
        Assert.Equal(2, firmware.Files!.Count);
        Assert.Contains(savedLog, l => l.StartsWith("Info: UEFI variables (Secure Boot keys, boot entries) and vTPM of app01 saved from its recovery checkpoint on HV01: its guest state file ",
            StringComparison.Ordinal));
        // The checkpoint's files go with the checkpoint.
        Assert.False(Directory.Exists(Path.Combine(vm.Folder, "Snapshots")));

        // A read that fails: a warning, and the backup goes on without it.
        host.FailNext[HyperVOps.GuestState] = new InvalidOperationException("Access to the path is denied.");
        var (failed, failedLog) = await BackUpAsync(session, vm);
        Assert.Null(failed.Vm.FirmwareState);
        Assert.False(failed.Vm.HasVtpm);
        Assert.Null(JsonSerializer.Deserialize<HyperVVmConfig>(failed.Metadata.Content)!.FirmwareState);
        Assert.Contains(failedLog, l => l.StartsWith("Warning: The UEFI variables (Secure Boot keys, boot entries) and vTPM of app01 could not be read from its recovery checkpoint on HV01: ",
            StringComparison.Ordinal) && l.Contains("Access to the path is denied.", StringComparison.Ordinal) && l.Contains("The disks are backed up all the same", StringComparison.Ordinal));

        // A generation 1 VM has no UEFI variables: nothing is read, nothing said.
        vm.Generation = 1;
        var calls = host.Calls.Count(c => c.StartsWith("guest-state ", StringComparison.Ordinal));
        var (bios, biosLog) = await BackUpAsync(session, vm);
        Assert.Null(bios.Vm.FirmwareState);
        Assert.Equal(calls, host.Calls.Count(c => c.StartsWith("guest-state ", StringComparison.Ordinal)));
        Assert.DoesNotContain(biosLog, l => l.Contains("UEFI variables", StringComparison.Ordinal));
        vm.Generation = 2;

        // A host agent from before guest state files: said, not warned about.
        agents.Capabilities = [];
        var (old, oldLog) = await BackUpAsync(session, vm);
        Assert.Null(old.Vm.FirmwareState);
        Assert.Equal(calls, host.Calls.Count(c => c.StartsWith("guest-state ", StringComparison.Ordinal)));
        Assert.Contains(oldLog, l => l.StartsWith("Info: The host agent on HV01 cannot read guest state files (it does not offer hyperv-guest-state-v1; an older version?), so the UEFI variables of app01 are not saved",
            StringComparison.Ordinal));
        Assert.DoesNotContain(oldLog, l => l.StartsWith("Warning:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_restore_uses_the_guest_state_only_of_a_vm_that_had_one_saved_and_through_an_agent_that_can_write_it()
    {
        var agent = new HyperVHostAgent(Guid.NewGuid(), "hv01", new HyperVHostFacts("HV01", "hv01.lab.example", "10.0.26100", null)) { Capabilities = [ProxyCapabilities.HyperVGuestState] };
        var state = new VmFirmwareState { Kind = VmFirmwareKinds.HyperVVmgs, Content = [1, 2, 3], HasVtpm = true };
        var vm = new HyperVVm("0f0e0d0c-0b0a-4909-8807-060504030201", "app01", "running", 2, "12.0", 2, 4L << 30, false, true, null, null, @"C:\VMs\app01", true, "hv01", true, [], [], null);
        var log = new ListLog();

        Assert.Same(state, HyperVGuestStateTransfer.Usable(new HyperVVmConfig(vm, "hv01", null, state), false, agent, "app01-copy", log));
        Assert.Empty(log.Lines);

        // A restore point from before guest state files: as before, said once.
        Assert.Null(HyperVGuestStateTransfer.Usable(new HyperVVmConfig(vm, "hv01", null), false, agent, "app01-copy", log));
        Assert.Equal(["Info: The restore point of app01 holds no UEFI variables (backed up before they were saved, or they could not be read then): app01-copy gets fresh ones from its Secure Boot template, as before."],
            log.Lines);

        // An older agent cannot write it: a warning that names what is lost.
        log.Lines.Clear();
        Assert.Null(HyperVGuestStateTransfer.Usable(new HyperVVmConfig(vm, "hv01", null, state), false, agent with { Capabilities = [] }, "app01-copy", log));
        Assert.Contains("Warning: The host agent on HV01 cannot write guest state files (it does not offer hyperv-guest-state-v1; an older version?): app01-copy gets fresh UEFI variables and no vTPM.",
            Assert.Single(log.Lines), StringComparison.Ordinal);

        // A computer's facts or a generation 1 VM: nothing to restore, nothing to say.
        log.Lines.Clear();
        Assert.Null(HyperVGuestStateTransfer.Usable(new HyperVVmConfig(vm, "hv01", null, state), true, agent, "app01-copy", log));
        Assert.Null(HyperVGuestStateTransfer.Usable(new HyperVVmConfig(vm with { Generation = 1 }, "hv01", null, state), false, agent, "app01-copy", log));
        Assert.Empty(log.Lines);
    }

    private static async Task<(IVmBackupSession Backup, List<string> Log)> BackUpAsync(HyperVHypervisorSession session, FakeVm vm)
    {
        var log = new ListLog();
        var backup = await session.BeginBackupAsync(new VmBackupRequest(vm.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "backdafuckup"), log, new InMemoryArtifactLedger(), Ct);
        await backup.DisposeAsync();
        return (backup, log.Lines);
    }

    private sealed class ListLog : IOperationLog
    {
        public List<string> Lines { get; } = [];

        public void Write(LogSeverity severity, string message, string? key = null)
        {
            lock (Lines)
            {
                Lines.Add($"{severity}: {message}");
            }
        }
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<string> CheckpointAsync(HyperVHypervisorSession session, ModuleHosts agents, FakeVm vm) =>
        (await session.RunAsync(agents[0], new HyperVCommand { Op = HyperVOps.Checkpoint, VmId = vm.Id, Consistency = 1 }, Ct)).Checkpoint!.SnapshotId;

    private static async Task<string> DefineAsync(HyperVHypervisorSession session, ModuleHosts agents, string folder, string name) =>
        (await session.RunAsync(agents[0], new HyperVCommand { Op = HyperVOps.DefineVm, Define = new HyperVVmDefinition(name, folder, 2, 2, 4L << 30, true, null, [], [], false, null) }, Ct))
        .VmId!;

    private static async Task<(HyperVHypervisorSession Session, ModuleHosts Agents)> OpenAsync(params FakeHyperVHost[] hosts)
    {
        var agents = new ModuleHosts(hosts);
        var session = (HyperVHypervisorSession)await new HyperVProvider(agents).OpenAsync(
            new ConnectionSettings(Guid.NewGuid(), HypervisorKind.HyperV, "hv01.lab.example", 0, new System.Net.NetworkCredential("LAB\\backup", "x"), default, [],
                new Dictionary<string, string>()), Ct);
        return (session, agents);
    }

    /// <summary>Host agents whose module runs against fake hosts; commands and answers go through the protocol's JSON, as on the wire.</summary>
    private sealed class ModuleHosts : IHyperVHosts
    {
        private readonly HyperVHostAgent[] _agents;
        private readonly Dictionary<Guid, FakeHyperVHost> _hosts = [];

        public ModuleHosts(FakeHyperVHost[] hosts)
        {
            _agents = [.. hosts.Select(h => new HyperVHostAgent(Guid.NewGuid(), h.ComputerName.ToLowerInvariant(),
                new HyperVHostFacts(h.ComputerName, $"{h.ComputerName.ToLowerInvariant()}.lab.example", "10.0.26100", null)))];
            for (var i = 0; i < hosts.Length; i++)
            {
                _hosts[_agents[i].ProxyId] = hosts[i];
            }
        }

        /// <summary>What the agents' hellos named (as an older agent: none).</summary>
        public IReadOnlyList<string> Capabilities { get; set; } = [ProxyCapabilities.HyperVGuestState];

        public HyperVHostAgent this[int index] => _agents[index] with { Capabilities = Capabilities };

        public List<HyperVCommand> Commands { get; } = [];

        /// <summary>The largest message either way, in bytes.</summary>
        public int Largest { get; private set; }

        public Action<HyperVCommand>? AfterAnswer { get; set; }

        public IReadOnlyList<HyperVHostAgent> Hosts() => [.. _agents.Select(a => a with { Capabilities = Capabilities })];

        public async Task<HyperVResult> RunAsync(Guid proxyId, HyperVCommand command, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var sent = Wire(new ProxyAgentMessage { Type = ProxyMessageTypes.HyperV, HyperV = command }).HyperV!;
            lock (Commands)
            {
                Commands.Add(sent);
            }

            var result = await HyperVModule.RunAsync(_hosts[proxyId], sent, cancellationToken);
            AfterAnswer?.Invoke(sent);
            return Wire(new ProxyAgentMessage { Type = ProxyMessageTypes.HyperV, HyperVResult = result }).HyperVResult!;
        }

        private ProxyAgentMessage Wire(ProxyAgentMessage message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ProxyAgentProtocol.Json);
            Assert.True(bytes.Length <= ProxyAgentProtocol.MaxMessage, $"A {message.HyperV?.Op ?? "reply"} message of {bytes.Length} bytes is over the agent protocol's limit.");
            Largest = Math.Max(Largest, bytes.Length);
            return JsonSerializer.Deserialize<ProxyAgentMessage>(bytes, ProxyAgentProtocol.Json)!;
        }

        public Task<IProxyDisk> OpenFileAsync(Guid proxyId, string path, VhdxCreateRequest? create, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IProxyDisk> UpdateFileAsync(Guid proxyId, string path, CancellationToken cancellationToken) => throw new NotSupportedException();

        public HyperVTunnel ExpectTunnel(Guid proxyId) => throw new NotSupportedException();
    }
}
