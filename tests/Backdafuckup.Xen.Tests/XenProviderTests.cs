using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Testing;
using Backdafuckup.Testing.Xapi;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen.Tests;

[Trait("Category", "Unit")]
public sealed class XenProviderTests : IAsyncDisposable
{
    private const long DiskSize = 8L * 1024 * 1024;
    private readonly FakeXenPool _pool = new();
    private readonly InMemoryArtifactLedger _ledger = new();
    private readonly List<string> _log = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _pool.DisposeAsync();

    private XenProvider Provider(
        CbtBitOrder? bitOrder = CbtBitOrder.MostSignificantBitFirst,
        XenHttpExportFormat exportFormat = XenHttpExportFormat.Vhd,
        XenHttpImportFormat importFormat = XenHttpImportFormat.Vhd,
        bool oneSnapshotPerStorage = true) => new(
        new XenOptions
        {
            CbtBitOrder = bitOrder,
            XapiRetryDelay = TimeSpan.FromMilliseconds(10),
            XapiRetryAttempts = 1,
            HttpExportFormat = exportFormat,
            HttpImportFormat = importFormat,
            SnapshotReleaseTimeout = TimeSpan.FromMilliseconds(300),
            OneSnapshotPerStorage = oneSnapshotPerStorage,
        },
        (_, host) => new XapiTransport(new Uri($"https://{host}/"), _pool.CreateHandler()));

    private static ConnectionSettings Settings(string password = "secret") => new(
        Guid.NewGuid(), HypervisorKind.XenServer, "xcp1", 443, new NetworkCredential("root", password),
        TlsTrustMode.Pinned, [], new Dictionary<string, string>());

    private IOperationLog Log => new ListLog(_log);

    [Fact]
    public async Task Test_connection_reports_platform_or_authentication_errors()
    {
        var ok = await Provider().TestConnectionAsync(Settings(), Ct);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("lab-pool", ok.Platform!.PlatformName);
        Assert.Equal("XCP-ng", ok.Platform.ProductName);

        var bad = await Provider().TestConnectionAsync(Settings("wrong"), Ct);
        Assert.False(bad.Success);
        Assert.Contains("Authentication failed", bad.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inventory_lists_vms_storage_and_nbd_networks()
    {
        var (vmUuid, _) = _pool.AddVm("web01", DiskSize, DiskSize / 2);
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        var inventory = await session.GetInventoryAsync(Ct);

        var vm = Assert.Single(inventory.Items, i => i.Kind == InventoryKind.Vm);
        Assert.Equal(vmUuid, vm.NativeId);
        Assert.Equal("2", vm.Properties["diskCount"]);
        Assert.Contains(inventory.Items, i => i.Kind == InventoryKind.Network && i.Properties["nbd"] == "tls");
        Assert.Equal(2, inventory.Items.Count(i => i.Kind == InventoryKind.Storage));
    }

    [Fact]
    public async Task Full_backup_reads_snapshot_over_nbd_and_commit_keeps_only_cbt_metadata()
    {
        var (vmUuid, disks) = _pool.AddVm("db01", DiskSize, DiskSize);
        var expected = disks.Select(_pool.DiskContent).ToList();
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        IReadOnlyList<ChangeToken?> tokens;
        await using (var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct))
        {
            Assert.Equal(2, backup.Disks.Count);
            Assert.NotEmpty(backup.Metadata.Content);
            Assert.Equal("db01", backup.Vm.Name);
            Assert.Single(backup.Vm.Nics);

            // Writes after the snapshot must not show up in the backup.
            _pool.WriteDisk(disks[0], 0, RandomNumberGenerator.GetBytes(4096));

            foreach (var (disk, i) in backup.Disks.Select((d, i) => (d, i)))
            {
                var changes = await backup.GetChangedExtentsAsync(disk, null, Log, Ct);
                Assert.True(changes.IsFull);
                Assert.Equal(expected[i], await ReadAllAsync(backup, disk));
            }

            tokens = backup.Disks.Select(backup.GetNewChangeToken).ToList();
            await backup.CommitAsync(Log, Ct);
        }

        Assert.All(tokens, t => Assert.NotNull(t));
        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        Assert.All(tokens, t => Assert.Equal("cbt_metadata", _pool.Records("VDI").Single(v => v.Str("uuid") == t!.Value).Str("type")));
        Assert.All(_pool.Records("VDI").Where(v => v.Str("snapshot_of") == "OpaqueRef:NULL"), v => Assert.True(v.Bool("cbt_enabled")));
        Assert.All(_ledger.Items, a => Assert.Equal(ArtifactState.Done, a.State));
    }

    [Fact]
    public async Task Incremental_backup_reports_exactly_the_written_blocks()
    {
        var (vmUuid, disks) = _pool.AddVm("app01", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var token = await FullBackupAsync(session, vmUuid);

        _pool.WriteDisk(disks[0], 3 * CbtBitmap.BlockSize, RandomNumberGenerator.GetBytes(CbtBitmap.BlockSize * 2));
        _pool.WriteDisk(disks[0], DiskSize - 10, RandomNumberGenerator.GetBytes(10));

        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var changes = await backup.GetChangedExtentsAsync(backup.Disks[0], token, Log, Ct);

        Assert.False(changes.IsFull, changes.FullReason);
        Assert.Equal(
            [new DiskExtent(3 * CbtBitmap.BlockSize, 2 * CbtBitmap.BlockSize), new DiskExtent(DiskSize - CbtBitmap.BlockSize, CbtBitmap.BlockSize)],
            changes.Extents);
    }

    [Theory]
    [InlineData(CbtBitOrder.MostSignificantBitFirst)]
    [InlineData(CbtBitOrder.LeastSignificantBitFirst)]
    public async Task Without_a_configured_bit_order_incrementals_cover_the_changes_in_whole_bitmap_bytes(CbtBitOrder platformOrder)
    {
        // Whatever order the platform uses, the default decoding reads the 512 KiB around every changed block.
        _pool.ChangedBlocksBitOrder = platformOrder;
        var (vmUuid, disks) = _pool.AddVm("app02", DiskSize);
        await using var session = await Provider(bitOrder: null).OpenAsync(Settings(), Ct);
        var token = await FullBackupAsync(session, vmUuid);

        _pool.WriteDisk(disks[0], 3 * CbtBitmap.BlockSize, RandomNumberGenerator.GetBytes(CbtBitmap.BlockSize * 2));
        _pool.WriteDisk(disks[0], 9 * CbtBitmap.BlockSize, RandomNumberGenerator.GetBytes(10));
        _pool.WriteDisk(disks[0], DiskSize - 10, RandomNumberGenerator.GetBytes(10));

        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var changes = await backup.GetChangedExtentsAsync(backup.Disks[0], token, Log, Ct);

        Assert.False(changes.IsFull, changes.FullReason);
        Assert.Equal(
            [new DiskExtent(0, 2L * CbtBitmap.ByteSpan), new DiskExtent(DiskSize - CbtBitmap.ByteSpan, CbtBitmap.ByteSpan)],
            changes.Extents);
        Assert.Contains(_log, l => l.Contains("256 KiB changed since the previous backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_changed_block_query_names_the_storage_managers_reason_and_the_cbt_state()
    {
        var (vmUuid, _) = _pool.AddVm("app04", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var token = await FullBackupAsync(session, vmUuid);
        _pool.ChangedBlocksError = new FakeXapiError("SR_BACKEND_FAILURE_460", "", "Failed to calculate changed blocks for given VDIs. [opterr=Source and target VDI are unrelated]", "");

        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var changes = await backup.GetChangedExtentsAsync(backup.Disks[0], token, Log, Ct);

        Assert.True(changes.IsFull);
        Assert.Equal(
            "changed blocks could not be determined (SR_BACKEND_FAILURE_460: Failed to calculate changed blocks for given VDIs. [opterr=Source and target VDI are unrelated])",
            changes.FullReason);
        var line = Assert.Single(_log, l => l.Contains("VDI.list_changed_blocks failed", StringComparison.Ordinal));
        Assert.Contains($"previous backup's tracking data {token!.Value} (type cbt_metadata", line, StringComparison.Ordinal);
        Assert.Contains("this backup's snapshot", line, StringComparison.Ordinal);
        Assert.Contains("storage Local storage, CBT on", line, StringComparison.Ordinal);
        var cause = Assert.Single(_log, l => l.Contains("Changed block tracking of app04", StringComparison.Ordinal));
        Assert.Contains("XAPI recorded no migration of the VM and no host restart since the previous backup's snapshot", cause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_broken_cbt_chain_names_the_migrations_and_host_restarts_since_the_previous_backup_once_per_vm()
    {
        var (vmUuid, _) = _pool.AddVm("app05", DiskSize, DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var token = await FullBackupAsync(session, vmUuid);
        var since = _pool.SnapshotTime(token!.Value);
        var second = _pool.AddHost("xcp-host-2");
        _pool.SetHostBootTime(_pool.HostRef, since.AddDays(-3));
        _pool.SetHostBootTime(second, since.AddMinutes(50));
        _pool.RecordMigration(vmUuid, "xcp-host-0", "xcp-host-1", since.AddHours(-2));
        _pool.RecordMigration(vmUuid, "xcp-host-1", "xcp-host-2", since.AddHours(1));
        _pool.AddMessage("VM_SNAPSHOTTED", "VM", vmUuid, "VM 'app05' snapshotted", since.AddHours(2));
        _pool.ChangedBlocksError = new FakeXapiError("SR_BACKEND_FAILURE_460", "", "Failed to calculate changed blocks for given VDIs. [opterr=Source and target VDI are unrelated]", "");

        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var first = await backup.GetChangedExtentsAsync(backup.Disks[0], token, Log, Ct);
        var other = await backup.GetChangedExtentsAsync(backup.Disks[1], token, Log, Ct);

        Assert.True(first.IsFull);
        Assert.True(other.IsFull);
        var cause = Assert.Single(_log, l => l.Contains("Changed block tracking of app05", StringComparison.Ordinal));
        string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        Assert.Contains(
            $"since the previous backup's snapshot ({Utc(since)}) XAPI recorded: host xcp-host-2 was restarted at {Utc(since.AddMinutes(50))}; " +
            $"app05 was migrated from host xcp-host-1 to host xcp-host-2 at {Utc(since.AddHours(1))}. On XCP-ng a migration",
            cause, StringComparison.Ordinal);
        Assert.DoesNotContain("xcp-host-0", cause, StringComparison.Ordinal);
        Assert.DoesNotContain("xcp-host-1 was restarted", cause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Falls_back_to_full_when_cbt_was_reset_or_metadata_is_gone()
    {
        var (vmUuid, disks) = _pool.AddVm("app03", DiskSize, DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var token = await FullBackupAsync(session, vmUuid);
        _pool.DisableCbt(disks[0]);

        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var reset = await backup.GetChangedExtentsAsync(backup.Disks[0], token, Log, Ct);
        var missing = await backup.GetChangedExtentsAsync(backup.Disks[1], new ChangeToken(XenTags.ChangeTokenKind, Guid.NewGuid().ToString()), Log, Ct);

        Assert.True(reset.IsFull);
        Assert.Contains("re-)enabled", reset.FullReason, StringComparison.Ordinal);
        Assert.Contains(_log, l => l.Contains("Changed block tracking of app03: XAPI recorded no migration", StringComparison.Ordinal));
        Assert.True(missing.IsFull);
        Assert.Contains("no longer exists", missing.FullReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commit_waits_while_xapi_holds_the_snapshot_disk_and_logs_who_uses_it()
    {
        var (vmUuid, _) = _pool.AddVm("busy01", DiskSize);
        _pool.DataDestroyInUse = 2;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        await backup.CommitAsync(Log, Ct);

        Assert.Contains(_log, l => l.Contains("still in use (VDI_IN_USE)", StringComparison.Ordinal) && l.Contains("no running operations; no VBDs", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("released by XAPI after", StringComparison.Ordinal));
        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        Assert.Contains(_pool.Records("VDI"), v => v.Str("type") == "cbt_metadata");
    }

    [Fact]
    public async Task A_snapshot_disk_held_too_long_is_kept_for_the_background_retry()
    {
        var (vmUuid, _) = _pool.AddVm("busy02", DiskSize);
        _pool.DataDestroyInUse = int.MaxValue;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using (var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct))
        {
            var ex = await Assert.ThrowsAsync<SnapshotCleanupDeferredException>(() => backup.CommitAsync(Log, Ct));
            Assert.Contains("still in use after", ex.Message, StringComparison.Ordinal);
            Assert.Contains("kept for now", ex.Message, StringComparison.Ordinal);
        }

        // The snapshot VM is gone (removed first, so that it does not block data_destroy). Disposing must not delete
        // the snapshot disk: it becomes the change tracking base once XAPI releases it.
        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        Assert.Contains(_pool.Records("VDI"), v => v.Bool("is_a_snapshot") && v.Str("type") == "user");
        var pending = Assert.Single(_ledger.Items, a => a.State == ArtifactState.CommitPending);
        Assert.Equal(XenArtifactKinds.SnapshotVdi, pending.Kind);

        // Later, the background retry finishes the commit.
        _pool.DataDestroyInUse = 0;
        await session.CommitArtifactAsync(pending, Log, Ct);

        Assert.Contains(_pool.Records("VDI"), v => v.Str("type") == "cbt_metadata");
        Assert.DoesNotContain(_pool.Records("VDI"), v => v.Bool("is_a_snapshot") && v.Str("type") == "user");
    }

    [Fact]
    public async Task A_snapshot_disk_still_referenced_by_its_snapshot_vm_is_detached_before_data_destroy()
    {
        // Ledger state left by older versions: the snapshot VM still exists when the snapshot disk is committed.
        // XAPI answers VDI_IN_USE for as long as the snapshot VM's (unattached) VBD references the disk.
        var (vmUuid, _) = _pool.AddVm("old01", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var snapshotVdi = Assert.Single(_ledger.Items, a => a.Kind == XenArtifactKinds.SnapshotVdi);
        var snapshotVm = Assert.Single(_ledger.Items, a => a.Kind == XenArtifactKinds.VmSnapshot);

        await session.CommitArtifactAsync(snapshotVdi, Log, Ct);
        Assert.Contains(_log, l => l.Contains("detached from snapshot 'backdafuckup test'", StringComparison.Ordinal));
        Assert.Contains(_pool.Records("VDI"), v => v.Str("uuid") == snapshotVdi.NativeId && v.Str("type") == "cbt_metadata");
        Assert.DoesNotContain(_log, l => l.Contains("VDI_IN_USE", StringComparison.Ordinal));

        await session.CommitArtifactAsync(snapshotVm, Log, Ct);
        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
    }

    [Fact]
    public async Task The_guest_is_frozen_exactly_around_the_vm_snapshot()
    {
        var (vmUuid, _) = _pool.AddVm("sql01", DiskSize);
        var quiescer = new RecordingQuiescer();
        _pool.OnSnapshot = _ => quiescer.Events.Add(quiescer.Frozen ? "snapshot while frozen" : "snapshot while NOT frozen");
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        await using var backup = await session.BeginBackupAsync(Request(vmUuid) with { Quiescer = quiescer }, Log, _ledger, Ct);

        Assert.Equal(["freeze", "snapshot while frozen", "thaw", "dispose"], quiescer.Events);
        var result = Assert.IsType<GuestFreezeResult>(backup.GuestFreeze);
        Assert.True(result.ApplicationConsistent);
        Assert.Contains(_log, l => l.Contains("Guest processing: application-consistent snapshot", StringComparison.Ordinal) && l.Contains("SqlServerWriter (Stable)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_guest_that_cannot_be_frozen_still_gets_a_crash_consistent_snapshot_with_the_reason()
    {
        var (vmUuid, _) = _pool.AddVm("sql02", DiskSize);
        var quiescer = new RecordingQuiescer { FailFreeze = "freezing the guest failed in the agent on sql02 (10.0.0.5): VSS_E_WRITERERROR_TIMEOUT." };
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        await using var backup = await session.BeginBackupAsync(Request(vmUuid) with { Quiescer = quiescer }, Log, _ledger, Ct);

        Assert.Contains(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        var result = Assert.IsType<GuestFreezeResult>(backup.GuestFreeze);
        Assert.False(result.ApplicationConsistent);
        Assert.Contains("10.0.0.5", result.Reason, StringComparison.Ordinal);
        Assert.Contains(_log, l => l.Contains("only crash-consistent", StringComparison.Ordinal));
    }

    private sealed class RecordingQuiescer : IGuestQuiescer
    {
        public List<string> Events { get; } = [];

        public bool Frozen { get; private set; }

        public string? FailFreeze { get; init; }

        public Task<IGuestFreeze> FreezeAsync(IOperationLog log, CancellationToken cancellationToken)
        {
            if (FailFreeze is not null)
            {
                throw new GuestQuiesceException(FailFreeze);
            }

            Events.Add("freeze");
            Frozen = true;
            return Task.FromResult<IGuestFreeze>(new FreezeHandle(this));
        }

        private sealed class FreezeHandle(RecordingQuiescer owner) : IGuestFreeze
        {
            public Task<GuestFreezeResult> ThawAsync(bool snapshotTaken, CancellationToken cancellationToken)
            {
                owner.Events.Add("thaw");
                owner.Frozen = false;
                return Task.FromResult(new GuestFreezeResult(true, null, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(2), [new GuestWriterResult("SqlServerWriter", "Stable", null)]));
            }

            public ValueTask DisposeAsync()
            {
                owner.Events.Add("dispose");
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Disposing_without_commit_removes_the_snapshot()
    {
        var (vmUuid, _) = _pool.AddVm("tmp01", DiskSize);
        var vdisBefore = _pool.Records("VDI").Count;
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        await using (var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct))
        {
            Assert.Contains(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        }

        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        Assert.Equal(vdisBefore, _pool.Records("VDI").Count);
        Assert.All(_ledger.Items, a => Assert.Equal(ArtifactState.Done, a.State));
    }

    [Fact]
    public async Task Reports_a_clear_error_when_no_nbd_network_is_available()
    {
        var (vmUuid, _) = _pool.AddVm("nonbd", DiskSize);
        _pool.NbdEnabled = false;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        var ex = await Assert.ThrowsAsync<XenNbdUnavailableException>(() => backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Transport: DiskTransportMode.NbdOnly), Ct));
        Assert.Contains("NBD", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Pool-wide network", ex.Message, StringComparison.Ordinal);
        Assert.Contains("xcp-host-1: 127.0.0.1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Falls_back_to_the_next_nbd_endpoint_and_names_the_failed_address()
    {
        var closedPort = ClosedPort();
        var (vmUuid, _) = _pool.AddVm("failover", DiskSize);
        _pool.UnreachableNbdEndpoints.Add(("127.0.0.1", closedPort));
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        // The first endpoint is chosen at random; open until the unreachable one was tried first (every open must still succeed).
        bool FailedOver() => _log.Any(l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains($"127.0.0.1:{closedPort} (host xcp-host-1, network Pool-wide network, TLS)", StringComparison.Ordinal));
        for (var i = 0; i < 64 && !FailedOver(); i++)
        {
            await using var reader = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Connections: 1, Transport: DiskTransportMode.NbdOnly), Ct);
        }

        Assert.True(FailedOver());
        Assert.Contains(_log, l => l.Contains("NBD: connected to 127.0.0.1:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lists_every_tried_nbd_endpoint_when_none_is_reachable()
    {
        var closedPort = ClosedPort();
        var (vmUuid, _) = _pool.AddVm("unreachable", DiskSize);
        _pool.UnreachableNbdEndpoints.Add(("127.0.0.1", closedPort));
        _pool.NbdReachable = false;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        var ex = await Assert.ThrowsAsync<XenNbdUnavailableException>(() => backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Connections: 1, Transport: DiskTransportMode.NbdOnly), Ct));
        Assert.Contains($"127.0.0.1:{closedPort} (host xcp-host-1, network Pool-wide network, TLS)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionRefused", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(XenHttpExportFormat.Vhd, false)]
    [InlineData(XenHttpExportFormat.Vhd, true)]
    [InlineData(XenHttpExportFormat.Raw, false)]
    public async Task Http_export_streams_the_snapshot_content(XenHttpExportFormat format, bool sparseBitmaps)
    {
        // 9 MiB + 1 sector: the last VHD block is partial; zero regions stay unallocated in the VHD stream.
        var (vmUuid, disks) = _pool.AddVm("export", (9L * 1024 * 1024) + 512);
        _pool.WriteDisk(disks[0], 4L * 1024 * 1024, new byte[2 * 1024 * 1024]);
        _pool.VhdExport = new VhdTestOptions { SparseBitmaps = sparseBitmaps };
        var expected = _pool.DiskContent(disks[0]);
        await using var session = await Provider(exportFormat: format).OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        await using var source = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Transport: DiskTransportMode.HttpExportOnly), Ct);
        Assert.Equal(format == XenHttpExportFormat.Vhd ? "http-export-vhd" : "http-export-raw", source.TransportName);
        Assert.Equal(expected, await StreamAllAsync(source));
        Assert.Equal([format == XenHttpExportFormat.Vhd ? "vhd" : "raw"], _pool.ExportRequests);
        Assert.Contains(_log, l => l.Contains($"HTTP export: GET https://xcp1/export_raw_vdi?vdi={backup.Disks[0].SnapshotDiskId}&format=", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("HTTP export from xcp1 finished", StringComparison.Ordinal));
        Assert.DoesNotContain(_log, l => l.Contains("session_id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Automatic_mode_falls_back_to_the_http_export_and_logs_the_transport_check()
    {
        var (vmUuid, disks) = _pool.AddVm("fallback", DiskSize);
        _pool.NbdEnabled = false;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        await using var source = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(), Ct);

        Assert.Equal(_pool.DiskContent(disks[0]), await StreamAllAsync(source));
        Assert.Contains(_log, l => l.Contains("selecting the transport (mode automatic", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("Networks with NBD purpose: Pool-wide network [nbd] (xcp-host-1: 127.0.0.1)", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("VDI.get_nbd_info", StringComparison.Ordinal) && l.Contains("returned 0 endpoint(s)", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains("falling back to the HTTP export", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("storage 'Local storage' is local to host xcp-host-1 (xcp1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nbd_is_preferred_in_automatic_mode_and_the_connection_is_logged()
    {
        var (vmUuid, _) = _pool.AddVm("prefer-nbd", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);

        await using var source = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Connections: 2), Ct);

        Assert.Equal("nbd", source.TransportName);
        Assert.Empty(_pool.ExportRequests);
        Assert.Contains(_log, l => l.Contains("NBD: connected to 127.0.0.1:", StringComparison.Ordinal) && l.Contains("(host xcp-host-1, network Pool-wide network, TLS) in", StringComparison.Ordinal) && l.Contains("TLS 1.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_truncated_http_export_fails_with_the_endpoint_and_task_state()
    {
        var (vmUuid, _) = _pool.AddVm("truncated", DiskSize);
        _pool.TruncateExportAfterBytes = 3 * 1024 * 1024;
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        await using var source = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Transport: DiskTransportMode.HttpExportOnly), Ct);

        var ex = await Assert.ThrowsAsync<XenHttpExportException>(() => StreamAllAsync(source));
        Assert.Contains("HTTP export from xcp1 failed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("truncated", ex.Message, StringComparison.Ordinal);
        Assert.Contains("XAPI task status: pending", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_vhd_stream_with_data_in_unused_sectors_is_rejected()
    {
        var (vmUuid, _) = _pool.AddVm("badbitmap", DiskSize);
        _pool.VhdExport = new VhdTestOptions { CorruptBitmap = true };
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        await using var source = await backup.OpenReaderAsync(backup.Disks[0], new DiskReaderOptions(Transport: DiskTransportMode.HttpExportOnly), Ct);

        var ex = await Assert.ThrowsAsync<XenHttpExportException>(() => StreamAllAsync(source));
        Assert.Contains("marked unused in the sector bitmap", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Xen:HttpExportFormat", ex.Message, StringComparison.Ordinal);
    }

    private static int ClosedPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task Restores_to_an_alternate_location_with_new_name_network_and_macs()
    {
        var (vmUuid, disks) = _pool.AddVm("web02", DiskSize);
        var original = _pool.DiskContent(disks[0]);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var (manifest, metadata) = await CaptureAsync(session, vmUuid);

        var targetSr = _pool.Uuid("SR", _pool.SecondSrRef);
        var targetNet = _pool.Uuid("network", _pool.SecondNetworkRef);
        var plan = new VmRestorePlan
        {
            Mode = RestoreMode.AlternateLocation,
            Manifest = manifest,
            Metadata = metadata,
            VmName = "web02-restored",
            DiskStorage = new Dictionary<string, string> { ["0"] = targetSr },
            NetworkMap = new Dictionary<string, string> { ["0"] = targetNet },
            RegenerateMacs = true,
            PowerOn = true,
            SessionId = Guid.NewGuid(),
        };

        await using (var restore = await session.BeginRestoreAsync(plan, Log, _ledger, Ct))
        {
            Assert.True((await restore.ValidateAsync(Ct)).Ok);
            await using var writer = await restore.CreateDiskAsync(new RestoreDiskTarget("0", disks[0], "disk", DiskSize, targetSr), Ct);
            await writer.WriteAsync(new ByteImage(original), null, Ct);
            await restore.CreateVmAsync(new Dictionary<string, string> { [disks[0]] = writer.DiskId }, Ct);
            var restored = await restore.CompleteAsync(Ct);
            Assert.Equal("web02-restored", restored.Name);
        }

        var vm = _pool.Records("VM").Single(v => v.Str("name_label") == "web02-restored");
        Assert.NotEqual(vmUuid, vm.Str("uuid"));
        Assert.Equal("Running", vm.Str("power_state"));
        var vif = _pool.Records("VIF").Single(v => v.Str("network") == _pool.SecondNetworkRef);
        Assert.NotEqual("aa:bb:cc:00:00:01", vif.Str("MAC"));
        var restoredVdi = _pool.Records("VDI").Single(v => v.Str("SR") == _pool.SecondSrRef);
        Assert.Equal(original, _pool.DiskContent(restoredVdi.Str("uuid")));
        Assert.All(_ledger.Items, a => Assert.Equal(ArtifactState.Done, a.State));
    }

    [Theory]
    [InlineData(XenHttpImportFormat.Vhd, "vhd")]
    [InlineData(XenHttpImportFormat.Raw, "raw")]
    public async Task Restore_uploads_only_blocks_with_data_as_vhd_or_everything_as_raw(XenHttpImportFormat format, string expectedFormat)
    {
        var (vmUuid, disks) = _pool.AddVm("sparse01", DiskSize);
        await using var session = await Provider(importFormat: format).OpenAsync(Settings(), Ct);
        var (manifest, metadata) = await CaptureAsync(session, vmUuid);

        // 8 MiB disk with data only in the second 2 MiB block.
        var content = new byte[DiskSize];
        new Random(7).NextBytes(content.AsSpan(3 * 1024 * 1024, 512 * 1024));
        var plan = new VmRestorePlan
        {
            Mode = RestoreMode.AlternateLocation, Manifest = manifest, Metadata = metadata, VmName = "sparse01-restored",
            DiskStorage = new Dictionary<string, string> { ["0"] = _pool.Uuid("SR", _pool.SecondSrRef) }, RegenerateMacs = true, SessionId = Guid.NewGuid(),
        };

        await using (var restore = await session.BeginRestoreAsync(plan, Log, _ledger, Ct))
        {
            await using var writer = await restore.CreateDiskAsync(new RestoreDiskTarget("0", disks[0], "disk", DiskSize, plan.DiskStorage["0"]), Ct);
            await writer.WriteAsync(new ByteImage(content), null, Ct);
            var upload = Assert.Single(_pool.ImportRequests);
            Assert.Equal(expectedFormat, upload.Format);
            Assert.Equal(upload.Bytes, writer.TransferredBytes);
            if (format == XenHttpImportFormat.Vhd)
            {
                Assert.True(upload.Bytes < 3L * 1024 * 1024, $"VHD upload of one data block was {upload.Bytes} bytes.");
                Assert.Contains(_log, l => l.Contains("as VHD, 1 of 4 blocks (2 MiB) contain data", StringComparison.Ordinal) && l.Contains("import_raw_vdi to xcp1", StringComparison.Ordinal));
            }
            else
            {
                Assert.Equal(DiskSize, upload.Bytes);
            }

            Assert.Equal(content, _pool.DiskContent(writer.DiskId));
        }
    }

    [Fact]
    public async Task Replacing_the_original_keeps_it_renamed_and_halted_and_failed_restores_roll_back()
    {
        var (vmUuid, disks) = _pool.AddVm("erp01", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var (manifest, metadata) = await CaptureAsync(session, vmUuid);
        var plan = new VmRestorePlan
        {
            Mode = RestoreMode.OriginalLocation,
            Manifest = manifest,
            Metadata = metadata,
            VmName = "erp01",
            DiskStorage = new Dictionary<string, string> { ["0"] = _pool.Uuid("SR", _pool.SrRef) },
            ReplaceExisting = true,
            SessionId = Guid.NewGuid(),
        };

        // A restore that fails after creating the disk leaves nothing behind and the original keeps its name.
        var vdiCount = _pool.Records("VDI").Count;
        await using (var failing = await session.BeginRestoreAsync(plan, Log, _ledger, Ct))
        {
            await failing.CreateDiskAsync(new RestoreDiskTarget("0", disks[0], "disk", DiskSize, plan.DiskStorage["0"]), Ct);
        }

        Assert.Equal(vdiCount, _pool.Records("VDI").Count);

        await using (var restore = await session.BeginRestoreAsync(plan, Log, _ledger, Ct))
        {
            Assert.True((await restore.ValidateAsync(Ct)).Ok);
            await using var writer = await restore.CreateDiskAsync(new RestoreDiskTarget("0", disks[0], "disk", DiskSize, plan.DiskStorage["0"]), Ct);
            await writer.WriteAsync(new ByteImage(_pool.DiskContent(disks[0])), null, Ct);
            await restore.CreateVmAsync(new Dictionary<string, string> { [disks[0]] = writer.DiskId }, Ct);
            await restore.CompleteAsync(Ct);
        }

        var replaced = _pool.Records("VM").Single(v => v.Str("uuid") == vmUuid);
        Assert.StartsWith("erp01 (replaced", replaced.Str("name_label"), StringComparison.Ordinal);
        Assert.Equal("Halted", replaced.Str("power_state"));
        var restored = Assert.Single(_pool.Records("VM"), v => v.Str("name_label") == "erp01");

        // The import beside the original gave the NIC a new MAC (XAPI does for a generated MAC); it gets the backed-up one back,
        // so the guest sees the same network adapter with its settings (lab check H13: dc2 got a new adapter and another DHCP address).
        var vif = _pool.Records("VIF").Single(v => v.Str("VM") == _pool.Ref("VM", restored.Str("uuid")));
        Assert.Equal("aa:bb:cc:00:00:01", vif.Str("MAC"));
        Assert.Contains(_log, l => l.Contains("NIC 0: MAC aa:bb:cc:00:00:01 as in the backup (the import had given it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replacing_follows_earlier_replacements_and_refuses_a_running_vm_of_the_same_name()
    {
        var (vmUuid, disks) = _pool.AddVm("erp02", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var (manifest, metadata) = await CaptureAsync(session, vmUuid);
        VmRestorePlan Plan(params string[] originalIds) => new()
        {
            Mode = RestoreMode.OriginalLocation,
            Manifest = manifest,
            Metadata = metadata,
            VmName = "erp02",
            DiskStorage = new Dictionary<string, string> { ["0"] = _pool.Uuid("SR", _pool.SrRef) },
            ReplaceExisting = true,
            OriginalVmIds = originalIds,
            PowerOn = true,
            SessionId = Guid.NewGuid(),
        };

        async Task<RestoredVm> RestoreAsync(VmRestorePlan plan)
        {
            await using var restore = await session.BeginRestoreAsync(plan, Log, _ledger, Ct);
            Assert.True((await restore.ValidateAsync(Ct)).Ok);
            await using var writer = await restore.CreateDiskAsync(new RestoreDiskTarget("0", disks[0], "disk", DiskSize, plan.DiskStorage["0"]), Ct);
            await writer.WriteAsync(new ByteImage(_pool.DiskContent(disks[0])), null, Ct);
            await restore.CreateVmAsync(new Dictionary<string, string> { [disks[0]] = writer.DiskId }, Ct);
            return await restore.CompleteAsync(Ct);
        }

        var first = await RestoreAsync(Plan());
        Assert.Equal(vmUuid, first.ReplacedVmId);

        // Without the replacement the original is the renamed VM again, while the VM that replaced it runs under the name:
        // refused, instead of running both.
        await using (var restore = await session.BeginRestoreAsync(Plan(), Log, _ledger, Ct))
        {
            var validation = await restore.ValidateAsync(Ct);
            Assert.Contains(validation.Errors, e => e.Contains($"A VM named 'erp02' ({first.VmId}, Running) is not the backed-up VM ({vmUuid}) and is not halted", StringComparison.Ordinal));
        }

        // With it, the VM in use now is the one replaced.
        var second = await RestoreAsync(Plan(vmUuid, first.VmId));
        Assert.Equal(first.VmId, second.ReplacedVmId);
        Assert.Contains(_log, l => l.Contains($"The original VM is erp02 ({first.VmId}): it replaced the backed-up VM ({vmUuid}) at an earlier restore", StringComparison.Ordinal));
        var vms = _pool.Records("VM").Where(v => v.Str("name_label").StartsWith("erp02", StringComparison.Ordinal)).ToDictionary(v => v.Str("uuid"));
        Assert.Equal(3, vms.Count);
        Assert.StartsWith("erp02 (replaced", vms[vmUuid].Str("name_label"), StringComparison.Ordinal);
        Assert.Equal(("Halted", "Halted"), (vms[vmUuid].Str("power_state"), vms[first.VmId].Str("power_state")));
        Assert.StartsWith("erp02 (replaced", vms[first.VmId].Str("name_label"), StringComparison.Ordinal);
        Assert.Equal(("erp02", "Running"), (vms[second.VmId].Str("name_label"), vms[second.VmId].Str("power_state")));
    }

    [Fact]
    public async Task Releasing_change_tokens_deletes_only_backdafuckups_own_tracking_data()
    {
        var (vmUuid, _) = _pool.AddVm("web05", DiskSize);
        var (_, foreignDisks) = _pool.AddVm("other", DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var own = await FullBackupAsync(session, vmUuid);

        await session.ReleaseChangeTokensAsync([own, new ChangeToken(XenTags.ChangeTokenKind, foreignDisks[0])], Log, Ct);

        Assert.DoesNotContain(_pool.Records("VDI"), v => v.Str("uuid") == own.Value);
        Assert.Contains(_pool.Records("VDI"), v => v.Str("uuid") == foreignDisks[0]);
        Assert.Contains(_log, l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains($"Disk {foreignDisks[0]} 'other disk 0' was not deleted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disks_marked_nobak_are_left_out_of_the_snapshot_and_restored_empty()
    {
        var (vmUuid, disks) = _pool.AddVm("app01", DiskSize, DiskSize, DiskSize);
        _pool.RenameDisk(disks[2], "app01 scratch [NOBAK]");
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        var (manifest, metadata) = await CaptureAsync(session, vmUuid);

        Assert.Equal(["0", "1"], manifest.Disks.Select(d => d.Key));
        var excluded = Assert.Single(manifest.ExcludedDisks);
        Assert.Equal(("2", disks[2], DiskSize, _pool.Uuid("SR", _pool.SrRef)), (excluded.Key, excluded.SourceDiskId, excluded.CapacityBytes, excluded.StorageId));
        Assert.DoesNotContain(_pool.Records("VDI"), v => v.Bool("is_a_snapshot") && v.Str("name_label").Contains("[NOBAK]", StringComparison.Ordinal));
        Assert.False(_pool.Records("VDI").Single(v => v.Str("uuid") == disks[2]).Bool("cbt_enabled"));
        Assert.Contains(_log, l => l.Contains("Disk app01 scratch [NOBAK] (8.0 MiB) is not backed up", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("created in", StringComparison.Ordinal) && l.Contains(": 2 disk(s) on 'Local storage' (99.9 % free).", StringComparison.Ordinal));

        var targetSr = _pool.Uuid("SR", _pool.SecondSrRef);
        var plan = new VmRestorePlan
        {
            Mode = RestoreMode.AlternateLocation, Manifest = manifest, Metadata = metadata, VmName = "app01-restored",
            DiskStorage = new Dictionary<string, string> { ["0"] = targetSr, ["1"] = targetSr, ["2"] = targetSr }, RegenerateMacs = true, SessionId = Guid.NewGuid(),
        };
        string emptyDisk;
        await using (var restore = await session.BeginRestoreAsync(plan, Log, _ledger, Ct))
        {
            Assert.True((await restore.ValidateAsync(Ct)).Ok);
            var mapping = new Dictionary<string, string>();
            foreach (var disk in manifest.Disks)
            {
                await using var writer = await restore.CreateDiskAsync(new RestoreDiskTarget(disk.Key, disk.SourceDiskId, disk.Name, DiskSize, targetSr), Ct);
                await writer.WriteAsync(new ByteImage(_pool.DiskContent(disk.SourceDiskId)), null, Ct);
                mapping[disk.SourceDiskId] = writer.DiskId;
            }

            // import_metadata needs every disk of the VM: the one left out comes back empty.
            emptyDisk = mapping[disks[2]] = await restore.CreateEmptyDiskAsync(new RestoreDiskTarget("2", disks[2], excluded.Name, DiskSize, targetSr), Ct);
            await restore.CreateVmAsync(mapping, Ct);
            await restore.CompleteAsync(Ct);
        }

        var vm = _pool.Records("VM").Single(v => v.Str("name_label") == "app01-restored");
        Assert.Equal(3, vm.Set("VBDs").Count);
        Assert.DoesNotContain(_pool.DiskContent(emptyDisk), b => b != 0);
        Assert.All(_ledger.Items, a => Assert.Equal(ArtifactState.Done, a.State));
    }

    [Fact]
    public async Task A_pool_that_cannot_leave_disks_out_snapshots_them_and_discards_them_unread()
    {
        var (vmUuid, disks) = _pool.AddVm("app02", DiskSize, DiskSize, DiskSize);
        _pool.RenameDisk(disks[1], "app02 temp [NOBAK]");
        _pool.SnapshotWithoutIgnoreVdis = true;
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        await using (var backup = await session.BeginBackupAsync(
            Request(vmUuid) with { Disks = new VmDiskSelection(false, [new VmDiskRef("2", disks[2], "app02 disk 2", DiskSize)]) }, Log, _ledger, Ct))
        {
            Assert.Equal(["0"], backup.Disks.Select(d => d.Key));
            Assert.Equal([("1", DiskExclusions.Marker), ("2", DiskExclusions.Job)], backup.ExcludedDisks.Select(d => (d.Key, d.Exclusion)));
            Assert.Contains(_log, l => l.Contains(
                "cannot leave disks out of a snapshot (MESSAGE_PARAMETER_COUNT_MISMATCH): the snapshot takes app02 temp [NOBAK], app02 disk 2 as well; they are not read", StringComparison.Ordinal));
            await backup.CommitAsync(Log, Ct);
        }

        // Their snapshots went with the VM's snapshot.
        Assert.DoesNotContain(_pool.Records("VDI"), v => v.Bool("is_a_snapshot") && v.Str("name_label") is "app02 temp [NOBAK]" or "app02 disk 2");
        Assert.DoesNotContain(_log, l => l.StartsWith("Warning:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disks_the_job_leaves_out_are_found_by_their_id_or_by_slot_name_and_size_and_an_entry_for_a_disk_that_is_gone_is_named()
    {
        var (vmUuid, disks) = _pool.AddVm("app03", DiskSize, DiskSize, DiskSize, DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);
        var selection = new VmDiskSelection(false,
        [
            new VmDiskRef("1", disks[1], "an old name", DiskSize),
            new VmDiskRef("2", "0b1e0000-0000-4000-8000-000000000002", "app03 disk 2", DiskSize),
            new VmDiskRef("3", "0b1e0000-0000-4000-8000-000000000003", "app03 disk 3", DiskSize * 2),
            new VmDiskRef("7", "0b1e0000-0000-4000-8000-000000000007", "scratch", DiskSize),
        ]);

        await using var backup = await session.BeginBackupAsync(Request(vmUuid) with { Disks = selection }, Log, _ledger, Ct);

        // Disk 3 has another size than the entry for its slot: it is read.
        Assert.Equal(["0", "3"], backup.Disks.Select(d => d.Key));
        Assert.Equal([("1", disks[1], DiskExclusions.Job), ("2", disks[2], DiskExclusions.Job)], backup.ExcludedDisks.Select(d => (d.Key, d.SourceDiskId, d.Exclusion)));
        Assert.Equal(2, _pool.Records("VDI").Count(v => v.Bool("is_a_snapshot")));
        Assert.False(_pool.Records("VDI").Single(v => v.Str("uuid") == disks[1]).Bool("cbt_enabled"));
        Assert.Contains(_log, l => l.Contains("Disk app03 disk 1 (8.0 MiB) is not backed up: the job leaves it out. A restore of the VM creates it as an empty disk.", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains(
            $"app03: the disk app03 disk 2 (2, 8 MiB) that the job leaves out has a new id ({disks[2]}, was 0b1e0000-0000-4000-8000-000000000002)", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains(
            "app03: the job leaves out the disk app03 disk 3 (3, 16 MiB, id 0b1e0000-0000-4000-8000-000000000003), which the VM no longer has", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("the job leaves out the disk scratch (7, 8 MiB", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("created in", StringComparison.Ordinal) && l.Contains(": 2 disk(s) on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_the_system_disk_keeps_the_disk_the_vm_boots_from_and_a_job_that_leaves_out_every_disk_takes_no_snapshot()
    {
        var (vmUuid, disks) = _pool.AddVm("app04", DiskSize, DiskSize, DiskSize);
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        await using (var backup = await session.BeginBackupAsync(Request(vmUuid) with { Disks = new VmDiskSelection(true, []) }, Log, _ledger, Ct))
        {
            Assert.Equal(["0"], backup.Disks.Select(d => d.Key));
            Assert.Equal(["1", "2"], backup.ExcludedDisks.Select(d => d.Key));
            Assert.Contains(_log, l => l.Contains("The job backs up only the system disk of app04: app04 disk 0 (0, 8 MiB).", StringComparison.Ordinal));
            await backup.CommitAsync(Log, Ct);
        }

        var all = new VmDiskSelection(false, [.. disks.Select((d, i) => new VmDiskRef(i.ToString(CultureInfo.InvariantCulture), d, $"app04 disk {i}", DiskSize))]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginBackupAsync(Request(vmUuid) with { Disks = all }, Log, _ledger, Ct));
        Assert.Equal("The job leaves out every disk of app04 (app04 disk 0, app04 disk 1, app04 disk 2): back up at least one of them, or take the VM out of the job.", error.Message);
        Assert.DoesNotContain(_pool.Records("VM"), v => v.Bool("is_a_snapshot"));
    }

    [Fact]
    public async Task The_disks_of_a_vm_and_the_storages_its_backup_reads_follow_the_jobs_choice()
    {
        var (vmUuid, disks) = _pool.AddVm("app05", DiskSize, DiskSize);
        _pool.RenameDisk(disks[1], "app05 swap [NOBAK]");
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        var listed = (await Assert.IsAssignableFrom<IVmDiskSource>(session).GetVmDisksAsync(vmUuid, Ct))!;

        Assert.Equal(
            [("0", disks[0], true, (string?)null), ("1", disks[1], false, "its name contains [NOBAK]")],
            listed.Select(d => (d.Key, d.SourceDiskId, d.Bootable, d.NotBackedUp)));
        Assert.Equal("Local storage", listed[0].StorageName);
        Assert.Null(await ((IVmDiskSource)session).GetVmDisksAsync(Guid.NewGuid().ToString(), Ct));

        var locator = Assert.IsAssignableFrom<IVmStorageLocator>(session);
        Assert.Equal([_pool.Uuid("SR", _pool.SrRef)], await locator.GetVmStorageIdsAsync(vmUuid, null, Ct));
        Assert.Empty((await locator.GetVmStorageIdsAsync(vmUuid, new VmDiskSelection(false, [new VmDiskRef("0", disks[0], "app05 disk 0", DiskSize)]), Ct))!);
    }

    [Fact]
    public async Task An_hvm_vm_boots_from_its_first_disk_whichever_disk_carries_the_bootable_flag_and_a_pv_vm_from_the_marked_one()
    {
        // Xen Orchestra sets the bootable flag on a data disk it adds when it creates a VM; the BIOS still boots disk 0.
        var (vmUuid, disks) = _pool.AddVm("app06", DiskSize, DiskSize);
        _pool.SetBootable(disks[0], false);
        _pool.SetBootable(disks[1], true);
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        Assert.Equal([("0", true), ("1", false)], (await ((IVmDiskSource)session).GetVmDisksAsync(vmUuid, Ct))!.Select(d => (d.Key, d.Bootable)));
        await using (var backup = await session.BeginBackupAsync(Request(vmUuid) with { Disks = new VmDiskSelection(true, []) }, Log, _ledger, Ct))
        {
            Assert.Equal(["0"], backup.Disks.Select(d => d.Key));
            Assert.True(backup.Disks[0].Bootable);
            Assert.False(Assert.Single(backup.ExcludedDisks).Bootable);
            Assert.Contains(_log, l => l.Contains("The job backs up only the system disk of app06: app06 disk 0 (0, 8 MiB).", StringComparison.Ordinal));
            await backup.CommitAsync(Log, Ct);
        }

        // A PV guest boots from the disk marked bootable (pygrub reads it).
        _pool.SetBootable(disks[1], true, pv: true);
        Assert.Equal([("0", false), ("1", true)], (await ((IVmDiskSource)session).GetVmDisksAsync(vmUuid, Ct))!.Select(d => (d.Key, d.Bootable)));
    }

    [Fact]
    public async Task A_nearly_full_storage_is_not_snapshotted_and_the_guest_is_not_frozen()
    {
        var (vmUuid, _) = _pool.AddVm("sql03", DiskSize);
        _pool.SetStorageUsage((1L << 40) - ((1L << 40) * 3 / 100));
        var quiescer = new RecordingQuiescer();
        await using var session = await Provider().OpenAsync(Settings(), Ct);

        var error = await Assert.ThrowsAsync<XenStorageSpaceException>(() => session.BeginBackupAsync(Request(vmUuid) with { Quiescer = quiescer }, Log, _ledger, Ct));

        Assert.Contains($"Storage 'Local storage' ({_pool.Uuid("SR", _pool.SrRef)}) has only 3.0 % free (30.7 GiB of 1.0 TiB)", error.Message, StringComparison.Ordinal);
        Assert.Contains("at least 5 % free", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_pool.Records("VM"), vm => vm.Bool("is_a_snapshot"));
        Assert.Empty(quiescer.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Snapshots_on_one_storage_wait_for_each_other_before_the_guest_is_frozen(bool oneSnapshotPerStorage)
    {
        var (vmA, _) = _pool.AddVm("sql-a", DiskSize);
        var (vmB, _) = _pool.AddVm("sql-b", DiskSize);
        var events = new List<string>();
        var aFrozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bFrozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await Provider(oneSnapshotPerStorage: oneSnapshotPerStorage).OpenAsync(Settings(), Ct);

        var a = BackupAsync(vmA, new HoldingQuiescer("a", events, aFrozen, releaseA.Task));
        await aFrozen.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var b = BackupAsync(vmB, new HoldingQuiescer("b", events, bFrozen, Task.CompletedTask));
        if (oneSnapshotPerStorage)
        {
            await Task.Delay(300, Ct);
            Assert.False(bFrozen.Task.IsCompleted, "the second VM was frozen while the first one held the storage");
        }
        else
        {
            await bFrozen.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        releaseA.SetResult();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        lock (events)
        {
            // Without the gate both guests are frozen at the same time; the order of the thaws is then up to XAPI.
            Assert.Equal(oneSnapshotPerStorage ? ["freeze a", "thaw a", "freeze b", "thaw b"] : ["freeze a", "freeze b"], oneSnapshotPerStorage ? events : events.Take(2));
            Assert.Equal(4, events.Count);
        }

        Assert.Equal(oneSnapshotPerStorage, _log.Any(l => l.Contains("for the snapshot of another VM on 'Local storage' (one snapshot at a time per storage)", StringComparison.Ordinal)));

        async Task BackupAsync(string vmUuid, IGuestQuiescer quiescer)
        {
            await Task.Yield();
            await using var backup = await session.BeginBackupAsync(Request(vmUuid) with { Quiescer = quiescer }, Log, _ledger, Ct);
        }
    }

    /// <summary>Records freeze and thaw, and holds the freeze until <paramref name="release"/> completes.</summary>
    private sealed class HoldingQuiescer(string name, List<string> events, TaskCompletionSource frozen, Task release) : IGuestQuiescer
    {
        public async Task<IGuestFreeze> FreezeAsync(IOperationLog log, CancellationToken cancellationToken)
        {
            Add($"freeze {name}");
            frozen.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return new Handle(() => Add($"thaw {name}"));
        }

        private void Add(string item)
        {
            lock (events)
            {
                events.Add(item);
            }
        }

        private sealed class Handle(Action thawed) : IGuestFreeze
        {
            public Task<GuestFreezeResult> ThawAsync(bool snapshotTaken, CancellationToken cancellationToken)
            {
                thawed();

                return Task.FromResult(new GuestFreezeResult(true, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), []));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static VmBackupRequest Request(string vmUuid) => new(vmUuid, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "backdafuckup test");

    private async Task<ChangeToken> FullBackupAsync(IHypervisorSession session, string vmUuid)
    {
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var token = backup.GetNewChangeToken(backup.Disks[0])!;
        await backup.CommitAsync(Log, Ct);
        return token;
    }

    private async Task<(RestorePointManifest Manifest, VmMetadataBlob Metadata)> CaptureAsync(IHypervisorSession session, string vmUuid)
    {
        await using var backup = await session.BeginBackupAsync(Request(vmUuid), Log, _ledger, Ct);
        var manifest = new RestorePointManifest
        {
            RestorePointId = Guid.NewGuid(),
            RepositoryId = Guid.NewGuid(),
            CreatedUtc = DateTimeOffset.UtcNow,
            Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.XenServer, "pool", vmUuid, backup.Vm.Name, backup.SnapshotId),
            Vm = backup.Vm,
            Chunking = new ManifestChunking(1024 * 1024, "sha256", "zstd"),
            Disks = backup.Disks.Select(d => new ManifestDisk
            {
                Key = d.Key,
                SourceDiskId = d.SourceDiskId,
                Name = d.Name,
                CapacityBytes = d.CapacityBytes,
                Index = new ManifestIndexRef("x", "x", 1),
                Stats = new DiskBackupStats(),
            }).ToList(),
            ExcludedDisks = [.. backup.ExcludedDisks.Select(d => new ManifestExcludedDisk(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, d.Bootable, d.StorageId, d.StorageName))],
        };
        var metadata = backup.Metadata;
        await backup.CommitAsync(Log, Ct);
        return (manifest, metadata);
    }

    private static async Task<byte[]> ReadAllAsync(IVmBackupSession backup, SnapshotDisk disk)
    {
        await using var source = await backup.OpenReaderAsync(disk, new DiskReaderOptions(Connections: 2, Transport: DiskTransportMode.NbdOnly), Ct);
        var reader = Assert.IsAssignableFrom<IDiskReader>(source);
        var data = new byte[reader.Capacity];
        const int block = 1024 * 1024;
        await Parallel.ForAsync(0L, (data.LongLength + block - 1) / block, Ct, async (i, ct) =>
        {
            var length = (int)Math.Min(block, data.LongLength - (i * block));
            await reader.ReadAsync(i * block, data.AsMemory((int)(i * block), length), ct);
        });
        return data;
    }

    private static async Task<byte[]> StreamAllAsync(IDiskSource source)
    {
        var reader = Assert.IsAssignableFrom<ISequentialDiskReader>(source);
        var data = new byte[reader.Capacity];
        long last = -1;
        await reader.StreamAsync(
            (offset, chunk, _) =>
            {
                Assert.True(offset > last, "the stream must deliver increasing offsets");
                last = offset;
                chunk.Span.CopyTo(data.AsSpan((int)offset));
                return ValueTask.CompletedTask;
            },
            Ct);
        return data;
    }

    private sealed class ListLog(List<string> lines) : IOperationLog
    {
        public void Write(LogSeverity severity, string message, string? key = null)
        {
            lock (lines)
            {
                lines.Add($"{severity}: {message}");
            }
        }
    }

    private sealed class ByteImage(byte[] content) : IDiskImageSource
    {
        public long Capacity => content.LongLength;

        public int ChunkSize => 1024 * 1024;

        /// <summary>Like a restore point: the chunks that are not all-zero.</summary>
        public IReadOnlyList<DiskExtent> DataExtents { get; } = Enumerable.Range(0, (int)((content.LongLength + (1024 * 1024) - 1) / (1024 * 1024)))
            .Select(i => new DiskExtent(i * 1024L * 1024, Math.Min(1024L * 1024, content.LongLength - (i * 1024L * 1024))))
            .Where(e => content.AsSpan((int)e.Offset, (int)e.Length).ContainsAnyExcept((byte)0))
            .ToList();

        public Stream OpenSequential(int prefetchChunks = 16, int workers = 8) => new MemoryStream(content, writable: false);

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            content.AsSpan((int)offset, destination.Length).CopyTo(destination.Span);
            return ValueTask.CompletedTask;
        }
    }
}
