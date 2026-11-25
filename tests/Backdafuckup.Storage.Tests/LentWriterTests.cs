using System.Security.Cryptography;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// Proxy to proxy (spec 2026-11-24-1246, stage 5) in the repository protocol: the server lends a writer of its connection
/// with a one-time token, a second connection (another proxy's, on the data port) writes chunks and a disk index into it
/// and reads the base restore point, and nothing else; the server commits. Its token works once and ends with the writer.
/// </summary>
public sealed class LentWriterTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-lent-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _serving = [];
    private readonly List<RepositoryCaller> _callers = [];
    private RepositoryHost? _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var caller in _callers)
        {
            await caller.DisposeAsync();
        }

        await _stop.CancelAsync();
        foreach (var serving in _serving)
        {
            try
            {
                await serving;
            }
            catch (Exception)
            {
                // Stopped.
            }
        }

        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        _stop.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A connection to the host: the host's lanes and the caller's.</summary>
    private (List<RepositoryLane> Host, RepositoryCaller Caller) Connection(string name)
    {
        var host = new List<RepositoryLane>();
        var caller = new List<RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            host.Add(new RepositoryLane(a));
            caller.Add(new RepositoryLane(b));
        }

        var connected = new RepositoryCaller(caller, name);
        _callers.Add(connected);
        return (host, connected);
    }

    /// <summary>The server's connection with a repository created on the host.</summary>
    private async Task<RemoteRepository> ServerAsync()
    {
        _host = new RepositoryHost();
        var (lanes, caller) = Connection("proxy proxy02");
        _serving.Add(_host.ServeAsync(lanes, _stop.Token));
        var id = Guid.NewGuid();
        var created = await caller.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, _root, ChunkSize, 3, 4L << 20), Ct);
        var repository = new RemoteRepository(id, _root, created.RepositoryUuid, () => caller, "proxy proxy02", hostProxyId: Guid.NewGuid());
        await repository.EnsureOpenAsync(Ct);
        return repository;
    }

    /// <summary>Another proxy's connection made with <paramref name="token"/> (as the data port serves it), and the repository as it sees it.</summary>
    private async Task<(RemoteRepository Repository, Task Served)> LentAsync(RemoteRepository server, string token)
    {
        var connection = Guid.NewGuid();
        Assert.Null(_host!.Claim(token, connection));
        var (lanes, caller) = Connection("proxy proxy02 (data port)");
        var served = _host.ServeGrantedAsync(token, lanes, _stop.Token);
        _serving.Add(served);
        var repository = new RemoteRepository(server.RepositoryId, string.Empty, Guid.Empty, () => caller, "proxy proxy02");
        await repository.EnsureOpenAsync(Ct);
        return (repository, served);
    }

    private static RestorePointManifest Manifest(IBackupRepository repo, Guid id, Guid? baseId, long capacity, ManifestIndexRef index) => new()
    {
        RestorePointId = id,
        RepositoryId = repo.Info.RepositoryId,
        CreatedUtc = DateTimeOffset.UtcNow,
        Kind = baseId is null ? RestorePointKind.Full : RestorePointKind.Incremental,
        BaseRestorePointId = baseId,
        Source = new ManifestSource(HypervisorKind.VSphere, "vcenter", "vm-1", "vm-1", null),
        Vm = new VmDescriptor { VmId = "vm-1", Name = "vm-1" },
        Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
        Disks = [new ManifestDisk { Key = "scsi0:0", SourceDiskId = "disk", Name = "disk", CapacityBytes = capacity, Index = index, Stats = new DiskBackupStats() }],
    };

    /// <summary>Writes the disk through <paramref name="writer"/>, chunk by chunk, and its index.</summary>
    private static async Task<ManifestIndexRef> WriteDiskAsync(IRepositoryWriter writer, byte[] disk)
    {
        var entries = new ChunkId[disk.Length / ChunkSize];
        for (var i = 0; i < entries.Length; i++)
        {
            var chunk = disk.AsMemory(i * ChunkSize, ChunkSize);
            entries[i] = ChunkId.Compute(chunk.Span);
            await writer.PutChunkAsync(entries[i], chunk, Ct);
        }

        return await writer.WriteDiskIndexAsync("scsi0:0", new ChunkIndex(ChunkSize, disk.Length, entries), Ct);
    }

    [Fact]
    public async Task A_lent_writer_takes_another_connections_chunks_and_index_and_the_server_commits_them()
    {
        var server = await ServerAsync();

        // A full by the server itself, the base of what follows.
        var first = RandomNumberGenerator.GetBytes(4 * ChunkSize);
        var baseId = Guid.CreateVersion7();
        await using (var writer = await server.BeginWriteAsync(baseId, "vm-1", null, Ct))
        {
            await writer.CommitAsync(Manifest(server, baseId, null, first.Length, await WriteDiskAsync(writer, first)), Ct);
        }

        // The incremental's writer lent to another proxy, which reads the base's index and writes the disk.
        var id = Guid.CreateVersion7();
        using var pin = server.Pin(baseId);
        await using var lending = await server.BeginWriteAsync(id, "vm-1", pin, Ct);
        var grant = await ((IProxyHostedWriter)lending).GrantAsync(baseId, Ct);
        var (lent, _) = await LentAsync(server, grant.Token);
        await using (var reader = await lent.OpenRestorePointAsync(baseId, Ct))
        {
            Assert.Equal(4, (await reader.ReadDiskIndexAsync("scsi0:0", Ct)).Entries.Length);
        }

        var second = first.ToArray();
        RandomNumberGenerator.Fill(second.AsSpan(ChunkSize, ChunkSize));
        var index = await WriteDiskAsync(lent.AttachWriter(grant.WriterHandle, id), second);
        await lending.CommitAsync(Manifest(server, id, baseId, second.Length, index), Ct);

        await using var committed = await server.OpenRestorePointAsync(id, Ct);
        var stored = await committed.ReadDiskIndexAsync("scsi0:0", Ct);
        var restored = new byte[second.Length];
        for (var i = 0; i < stored.Entries.Length; i++)
        {
            await server.Chunks.ReadAsync(stored.Entries[i], restored.AsMemory(i * ChunkSize, ChunkSize), Ct);
        }

        Assert.Equal(second, restored);
    }

    [Fact]
    public async Task A_lent_connection_may_do_nothing_else_its_token_works_once_and_ends_with_the_writer()
    {
        var server = await ServerAsync();
        var other = Guid.CreateVersion7();
        await using (var writer = await server.BeginWriteAsync(other, "vm-2", null, Ct))
        {
            await writer.CommitAsync(Manifest(server, other, null, ChunkSize, await WriteDiskAsync(writer, new byte[ChunkSize])), Ct);
        }

        var id = Guid.CreateVersion7();
        var lending = await server.BeginWriteAsync(id, "vm-1", null, Ct);
        var grant = await ((IProxyHostedWriter)lending).GrantAsync(null, Ct);
        var (lent, served) = await LentAsync(server, grant.Token);

        // Not the server's other restore points, not deleting, not committing: only the lent writer.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => lent.OpenRestorePointAsync(other, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => lent.DeleteRestorePointAsync(other, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await lent.AttachWriter(grant.WriterHandle, id).CommitAsync(Manifest(server, id, null, 0, null!), Ct));

        // A second connection with the same token is refused; so is an unknown one.
        Assert.Equal("the token was used already", _host!.Claim(grant.Token, Guid.NewGuid()));
        Assert.StartsWith("the token is unknown here", _host.Claim("guessed", Guid.NewGuid()), StringComparison.Ordinal);

        // The server lets go of the writer: the token is void and the lent connection ends.
        await lending.DisposeAsync();
        await served.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.StartsWith("the token is unknown here", _host.Claim(grant.Token, Guid.NewGuid()), StringComparison.Ordinal);
    }
}
