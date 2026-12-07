using System.Security.Cryptography;
using System.Text.Json;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// Frames above <see cref="RepositoryLane.MaxFrame"/> between sides that announce them: a copy between proxies failed for
/// every restore point of a large computer, as the files of one (its compressed indexes, about 22 MB) went in one answer
/// ("A repository frame of 22231672 bytes exceeds the limit of 17825792"). A side from before keeps the limit and gets a
/// clear error, never a frame it cannot take.
/// </summary>
public sealed class RemoteLargeFrameTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;

    /// <summary>Random chunk ids: the index stays above the frame limit when compressed, as a real one does.</summary>
    private const int Entries = 600_000;

    private readonly List<string> _roots = [];
    private readonly List<IAsyncDisposable> _lanes = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly RepositoryHost _host = new();
    private readonly Guid _hostProxy = Guid.NewGuid();
    private RepositoryCaller? _caller;
    private Task? _serving;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_caller is not null)
        {
            await _caller.DisposeAsync();
        }

        await _stop.CancelAsync();
        try
        {
            await (_serving ?? Task.CompletedTask);
        }
        catch (Exception)
        {
            // Stopped.
        }

        await _host.DisposeAsync();
        foreach (var lane in _lanes)
        {
            await lane.DisposeAsync();
        }

        _stop.Dispose();
        foreach (var root in _roots.Where(Directory.Exists))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A connection from the caller to the host; false on a side: its lanes behave as from before large frames.</summary>
    private void Connect(bool callerTakesLargeFrames = true, bool hostTakesLargeFrames = true)
    {
        var host = new List<RepositoryLane>();
        var caller = new List<RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            host.Add(new RepositoryLane(a, hostTakesLargeFrames));
            caller.Add(new RepositoryLane(b, callerTakesLargeFrames));
        }

        _caller = new RepositoryCaller(caller, "proxy proxy01");
        _serving = _host.ServeAsync(host, _stop.Token);
    }

    private async Task<RemoteRepository> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdfu-large-" + Guid.NewGuid().ToString("N"));
        _roots.Add(root);
        var id = Guid.NewGuid();
        var created = await _caller!.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, root, ChunkSize, 3, 4L << 20), Ct);
        var repository = new RemoteRepository(id, root, created.RepositoryUuid, () => _caller, "proxy proxy01", hostProxyId: _hostProxy);
        await repository.EnsureOpenAsync(Ct);
        return repository;
    }

    private RepositoryLane Lane(System.Net.WebSockets.WebSocket socket, bool takesLargeFrames = true)
    {
        var lane = new RepositoryLane(socket, takesLargeFrames);
        _lanes.Add(lane);
        return lane;
    }

    /// <summary>A restore point of one disk whose index holds <see cref="Entries"/> random chunk ids (the chunks are not stored).</summary>
    private static async Task<ChunkId[]> WriteAsync(RemoteRepository repository, Guid id)
    {
        var entries = new ChunkId[Entries];
        var bytes = RandomNumberGenerator.GetBytes(Entries * ChunkId.Size);
        for (var i = 0; i < Entries; i++)
        {
            entries[i] = ChunkId.FromBytes(bytes.AsSpan(i * ChunkId.Size, ChunkId.Size));
        }

        var index = new ChunkIndex(ChunkSize, (long)Entries * ChunkSize, entries);
        await using var writer = await repository.BeginWriteAsync(id, "pc-1", null, Ct);
        var disk = await writer.WriteDiskIndexAsync("disk0", index, Ct);
        await writer.CommitAsync(new RestorePointManifest
        {
            RestorePointId = id,
            RepositoryId = repository.Info.RepositoryId,
            CreatedUtc = DateTimeOffset.UtcNow,
            Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.VSphere, "vcenter", "pc-1", "pc-1", null),
            Vm = new VmDescriptor { VmId = "pc-1", Name = "pc-1" },
            Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
            Disks = [new ManifestDisk { Key = "disk0", SourceDiskId = "disk0", Name = "disk0", CapacityBytes = index.DiskSize, Index = disk, Stats = new DiskBackupStats() }],
        }, Ct);
        return entries;
    }

    [Fact]
    public async Task A_lane_sends_a_frame_above_the_limit_only_to_a_side_that_announced_larger_frames()
    {
        var large = RandomNumberGenerator.GetBytes(RepositoryLane.MaxFrame + 1024);
        var (a, b) = InMemoryWebSockets.Pair();
        var sender = Lane(a);
        var receiver = Lane(b);

        // Nothing announced yet: the frame is refused before anything is sent.
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => sender.SendAsync(1, FrameKind.Reply, 0, default, large, Ct));
        Assert.Contains("has not announced larger frames", refused.Message, StringComparison.Ordinal);

        var announcement = sender.ReceiveAsync(Ct);
        await receiver.SendAsync(2, FrameKind.Request, 0, default, default, Ct);
        (await announcement)!.Dispose();
        Assert.True(sender.PeerTakesLargeFrames);

        var receiving = receiver.ReceiveAsync(Ct);
        await sender.SendAsync(3, FrameKind.Reply, 0, default, large, Ct);
        using (var frame = await receiving)
        {
            Assert.Equal(3, frame!.Id);
            Assert.True(frame.Data.Span.SequenceEqual(large));
        }

        // A side from before announces nothing: it never gets such a frame, and the lane goes on.
        var (c, d) = InMemoryWebSockets.Pair();
        var current = Lane(c);
        var older = Lane(d, takesLargeFrames: false);
        var fromOlder = current.ReceiveAsync(Ct);
        await older.SendAsync(4, FrameKind.Request, 0, default, default, Ct);
        (await fromOlder)!.Dispose();
        Assert.False(current.PeerTakesLargeFrames);
        await Assert.ThrowsAsync<InvalidDataException>(() => current.SendAsync(4, FrameKind.Reply, 0, default, large, Ct));
        var small = older.ReceiveAsync(Ct);
        await current.SendAsync(4, FrameKind.Reply, 0, default, new byte[10], Ct);
        using (var frame = await small)
        {
            Assert.Equal(10, frame!.Data.Length);
        }
    }

    [Fact]
    public async Task The_lanes_of_a_connection_share_what_the_other_side_announced()
    {
        var (a, b) = InMemoryWebSockets.Pair();
        var (c, _) = InMemoryWebSockets.Pair();
        var first = Lane(a);
        var second = Lane(c);
        RepositoryLane.ShareAnnouncements([first, second]);

        var announcement = first.ReceiveAsync(Ct);
        await Lane(b).SendAsync(1, FrameKind.Reply, 0, default, default, Ct);
        (await announcement)!.Dispose();

        Assert.True(second.PeerTakesLargeFrames);
    }

    [Fact]
    public async Task The_steps_of_a_copy_between_proxies_carry_a_restore_point_whose_files_pass_the_frame_limit()
    {
        Connect();
        var source = await CreateAsync();
        var target = await CreateAsync();
        var id = Guid.CreateVersion7();
        var entries = await WriteAsync(source, id);

        // As RepositoryCopier reads it: the files in one answer, the chunks the restore point needs, then the files into an import.
        var files = await source.ReadRestorePointFilesAsync(id, Ct);
        Assert.True(files.Sum(f => f.Content.Length) > RepositoryLane.MaxFrame);
        Assert.Equal(Entries, (await source.ListRestorePointChunksAsync(id, Ct)).Count);

        var manifest = JsonSerializer.Deserialize(files[0].Content, CoreJsonContext.Default.RestorePointManifest)!;
        var copyId = Guid.CreateVersion7();
        var import = target.BeginImport(copyId, manifest);
        await using (import)
        {
            foreach (var file in files.Skip(1))
            {
                await import.WriteFileAsync(file.Name, file.Content, Ct);
            }

            await import.CommitAsync(null, Ct);
        }

        await using var reader = await target.OpenRestorePointAsync(copyId, Ct);
        Assert.Equal(entries, (await reader.ReadDiskIndexAsync("disk0", Ct)).Entries);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Between_a_side_from_before_and_a_current_one_a_large_answer_or_request_fails_clearly_and_the_connection_goes_on(
        bool callerTakesLargeFrames, bool hostTakesLargeFrames)
    {
        Connect(callerTakesLargeFrames, hostTakesLargeFrames);
        var source = await CreateAsync();
        var target = await CreateAsync();
        var id = Guid.CreateVersion7();
        await WriteAsync(source, id);

        var failed = await Assert.ThrowsAnyAsync<Exception>(() => source.ReadRestorePointFilesAsync(id, Ct));
        Assert.Contains("exceeds the limit", failed.Message, StringComparison.Ordinal);

        // A large request is refused before it is sent: the host never gets part of a file.
        var manifest = new RestorePointManifest
        {
            RestorePointId = id,
            RepositoryId = target.Info.RepositoryId,
            CreatedUtc = DateTimeOffset.UtcNow,
            Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.VSphere, "vcenter", "pc-1", "pc-1", null),
            Vm = new VmDescriptor { VmId = "pc-1", Name = "pc-1" },
            Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
            Disks = [],
        };
        var import = target.BeginImport(Guid.CreateVersion7(), manifest);
        await using (import)
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => import.WriteFileAsync("disk-disk0.idx", new byte[RepositoryLane.MaxFrame], Ct));
            Assert.Contains("exceeds the limit", refused.Message, StringComparison.Ordinal);
        }

        Assert.True(await source.ContainsRestorePointAsync(id, Ct));
    }
}
