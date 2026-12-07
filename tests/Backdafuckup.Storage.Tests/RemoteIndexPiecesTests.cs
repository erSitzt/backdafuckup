using System.Security.Cryptography;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// Indexes larger than a frame on a repository connection: a large disk's index (32 bytes per chunk) passed the 17 MiB frame
/// limit and failed copies between proxies ("A repository frame of 22231672 bytes exceeds the limit"). They now go as an
/// upload when written and as items when read; small indexes keep their single frame.
/// </summary>
public sealed class RemoteIndexPiecesTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;

    /// <summary>Entries of an index larger than <see cref="RepositoryCaller.WholeData"/> and than a frame.</summary>
    private const int LargeEntries = 600_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-pieces-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _stop = new();
    private readonly RepositoryHost _host = new();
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
        _stop.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>The server's connection to a repository on the host, as a proxy serves it.</summary>
    /// <param name="callerTakesLargeFrames">False: the caller's lanes behave as from before frames above the limit.</param>
    private async Task<RemoteRepository> RemoteAsync(bool callerTakesLargeFrames = true)
    {
        var host = new List<RepositoryLane>();
        var caller = new List<RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            host.Add(new RepositoryLane(a));
            caller.Add(new RepositoryLane(b, callerTakesLargeFrames));
        }

        _caller = new RepositoryCaller(caller, "proxy proxy01");
        _serving = _host.ServeAsync(host, _stop.Token);
        var id = Guid.NewGuid();
        var created = await _caller.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, _root, ChunkSize, 3, 4L << 20), Ct);
        var repository = new RemoteRepository(id, _root, created.RepositoryUuid, () => _caller, "proxy proxy01", hostProxyId: Guid.NewGuid());
        await repository.EnsureOpenAsync(Ct);
        return repository;
    }

    /// <summary>An index of <paramref name="entries"/> chunks: zero chunks, with three written chunks at its start, middle and end.</summary>
    private static async Task<ChunkIndex> IndexAsync(IRepositoryWriter writer, int entries)
    {
        var ids = new ChunkId[entries];
        foreach (var at in new[] { 0, entries / 2, entries - 1 })
        {
            var chunk = RandomNumberGenerator.GetBytes(ChunkSize);
            ids[at] = ChunkId.Compute(chunk);
            await writer.PutChunkAsync(ids[at], chunk, Ct);
        }

        return new ChunkIndex(ChunkSize, (long)entries * ChunkSize, ids);
    }

    private static RestorePointManifest Manifest(IBackupRepository repo, Guid id, long capacity, ManifestIndexRef disk, ManifestIndexRef tree, long treeLength) => new()
    {
        RestorePointId = id,
        RepositoryId = repo.Info.RepositoryId,
        CreatedUtc = DateTimeOffset.UtcNow,
        Kind = RestorePointKind.Full,
        Source = new ManifestSource(HypervisorKind.VSphere, "vcenter", "pc-1", "pc-1", null),
        Vm = new VmDescriptor { VmId = "pc-1", Name = "pc-1" },
        Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
        Disks = [new ManifestDisk { Key = "disk0", SourceDiskId = "disk0", Name = "disk0", CapacityBytes = capacity, Index = disk, Stats = new DiskBackupStats() }],
        FileTrees = [new ManifestFileTree { Key = "c", Name = "C:", Index = tree, RootLength = treeLength, Root = new FileTreeRootMeta(0755, 0, 0, 0) }],
    };

    [Theory]
    [InlineData(LargeEntries)]
    [InlineData(1_000)]
    public async Task A_disk_index_and_a_file_tree_index_of_any_size_are_written_and_read_over_the_connection(int entries)
    {
        var repository = await RemoteAsync();
        var raw = ChunkIndexFormat.HeaderSize + (long)entries * ChunkId.Size;
        Assert.Equal(entries == LargeEntries, raw > RepositoryLane.MaxFrame);

        var id = Guid.CreateVersion7();
        ChunkIndex disk, tree;
        await using (var writer = await repository.BeginWriteAsync(id, "pc-1", null, Ct))
        {
            disk = await IndexAsync(writer, entries);
            tree = await IndexAsync(writer, entries);
            var diskRef = await writer.WriteDiskIndexAsync("disk0", disk, Ct);
            var treeRef = await writer.WriteFileTreeIndexAsync("c", tree, Ct);
            await writer.CommitAsync(Manifest(repository, id, disk.DiskSize, diskRef, treeRef, tree.DiskSize), Ct);
        }

        await using var reader = await repository.OpenRestorePointAsync(id, Ct);
        var readDisk = await reader.ReadDiskIndexAsync("disk0", Ct);
        var readTree = await reader.ReadFileTreeIndexAsync("c", Ct);
        Assert.Equal((disk.ChunkSize, disk.DiskSize), (readDisk.ChunkSize, readDisk.DiskSize));
        Assert.Equal(disk.Entries, readDisk.Entries);
        Assert.Equal(tree.Entries, readTree.Entries);

        // The connection still serves calls afterwards: no item or piece was left over.
        Assert.Equal(disk.Entries, (await reader.ReadDiskIndexAsync("disk0", Ct)).Entries);
    }

    [Fact]
    public async Task A_caller_that_takes_no_pieces_gets_an_error_for_a_large_index_and_not_a_hang()
    {
        // A caller from before the pieces also takes no frames above the limit (RemoteLargeFrameTests).
        var repository = await RemoteAsync(callerTakesLargeFrames: false);
        var id = Guid.CreateVersion7();
        await using (var writer = await repository.BeginWriteAsync(id, "pc-1", null, Ct))
        {
            var disk = await IndexAsync(writer, LargeEntries);
            var small = await IndexAsync(writer, 10);
            await writer.CommitAsync(Manifest(repository, id, disk.DiskSize, await writer.WriteDiskIndexAsync("disk0", disk, Ct),
                await writer.WriteFileTreeIndexAsync("c", small, Ct), small.DiskSize), Ct);
        }

        // As a caller from before the pieces asks: the host answers in one frame, which is too large, and says so.
        using var openReply = await _caller!.CallAsync(RepoOp.OpenRestorePoint, new IdArgs(repository.RepositoryId, id), default, Ct);
        var opened = RepositoryCaller.Read<HandleAnswer>(openReply);
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => _caller.CallAsync(RepoOp.ReadDiskIndex, new KeyArgs(opened.Handle, "disk0"), default, Ct));
        Assert.Contains("exceeds the limit", failed.Message, StringComparison.Ordinal);

        // A small index still comes in one reply to such a caller.
        using var reply = await _caller.CallAsync(RepoOp.ReadFileTreeIndex, new KeyArgs(opened.Handle, "c"), default, Ct);
        Assert.Equal(10, ChunkIndexFormat.Deserialize(reply.Data.Span).Entries.Length);
    }
}
