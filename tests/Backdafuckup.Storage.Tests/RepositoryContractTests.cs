using System.Security.Cryptography;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// What every repository must do, written against the interfaces only (spec 2026-11-24-1246): the directory repository
/// passes it here; a repository on a backup proxy, reached through the server's remote view, must pass the same tests.
/// Only the asynchronous members are used, as callers that may cross the network do.
/// </summary>
public abstract class RepositoryContractTests : IAsyncDisposable
{
    protected const int ChunkSize = 64 * 1024;

    // GC only deletes chunks older than its safety window; the tests run "in the future" so that the window is passed.
    protected readonly FakeTimeProvider Time = new(DateTimeOffset.UtcNow.AddHours(1));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new, empty repository for one test.</summary>
    protected abstract Task<IBackupRepository> CreateAsync();

    /// <summary>The format the repository reports: 2 (packs), 3 when encrypted.</summary>
    protected virtual int ExpectedFormatVersion => 2;

    public abstract ValueTask DisposeAsync();

    [Fact]
    public async Task A_committed_restore_point_is_found_read_back_and_verified()
    {
        var repo = await CreateAsync();
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 5);
        var id = await BackupAsync(repo, "vm-1", disk);

        Assert.NotNull(await repo.TryGetManifestAsync(id, Ct));
        Assert.Null(await repo.TryGetManifestAsync(Guid.NewGuid(), Ct));
        Assert.True(await ((IRepositoryTransfer)repo).ContainsRestorePointAsync(id, Ct));
        await using (var reader = await repo.OpenRestorePointAsync(id, Ct))
        {
            Assert.Equal(disk, await RestoreAsync(reader.Chunks, await reader.ReadDiskIndexAsync("0", Ct)));
        }

        var verify = await repo.VerifyAsync(id, VerifyDepth.Full, null, Ct);
        Assert.True(verify.Ok, string.Join("; ", verify.Problems));
        // A volume reports its size; object storage without a quota reports no limit.
        var stats = await repo.GetStorageStatsAsync(Ct);
        Assert.True(stats.TotalBytes > 0 || stats.FreeBytes == long.MaxValue, $"{stats}");
    }

    [Fact]
    public async Task Reuse_is_answered_in_one_batch_and_protects_the_chunks_until_the_commit()
    {
        var repo = await CreateAsync();
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 4);
        var old = await BackupAsync(repo, "vm-1", disk);
        var ids = Ids(disk);
        await repo.DeleteRestorePointAsync(old, Ct); // its chunks are unreferenced now
        Time.Advance(TimeSpan.FromHours(1)); // and older than GC's safety window

        var id = Guid.CreateVersion7();
        await using (var writer = await repo.BeginWriteAsync(id, "vm-1", null, Ct))
        {
            var unknown = ChunkId.Compute(RandomNumberGenerator.GetBytes(ChunkSize));
            ChunkId[] asked = [.. ids, unknown];
            var reused = new bool[asked.Length];
            await writer.TryReuseChunksAsync(asked, reused, Ct);
            Assert.Equal([.. ids.Select(_ => true), false], reused);

            // GC while the writer is open keeps the reused chunks.
            await repo.CollectGarbageAsync(null, Ct);
            var index = new ChunkIndex(ChunkSize, disk.Length, [.. ids]);
            var indexRef = await writer.WriteDiskIndexAsync("0", index, Ct);
            var blob = await writer.WriteBlobAsync("vm-metadata", "test", new MemoryStream("metadata"u8.ToArray()), Ct);
            await writer.CommitAsync(Manifest(repo, id, "vm-1", disk.Length, indexRef, blob), Ct);
        }

        var verify = await repo.VerifyAsync(id, VerifyDepth.Full, null, Ct);
        Assert.True(verify.Ok, string.Join("; ", verify.Problems));
    }

    [Fact]
    public async Task A_restore_point_comes_in_as_stored_chunks_and_files_and_an_uncommitted_one_leaves_nothing()
    {
        var repo = await CreateAsync();
        var transfer = (IRepositoryTransfer)repo;
        var sourceRoot = Path.Combine(Path.GetTempPath(), "bdfu-import-source-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The restore point in another repository: its files and stored chunks, as a move or a restore from tape brings them.
            await using var source = await LocalDirectoryRepository.CreateAsync(sourceRoot, Ct, ChunkSize, 3, Time);
            var disk = RandomNumberGenerator.GetBytes(ChunkSize * 5);
            var sourceId = await BackupAsync(source, "vm-1", disk);
            var files = await source.ReadRestorePointFilesAsync(sourceId, Ct);
            var original = System.Text.Json.JsonSerializer.Deserialize(files[0].Content, CoreJsonContext.Default.RestorePointManifest)!;
            var stored = new List<(ChunkId Id, byte[] Record)>();
            await foreach (var chunk in ((IChunkLocator)source).ReadStoredAsync(((IChunkLocator)source).PlanRead(await source.ListRestorePointChunksAsync(sourceId, Ct)), Ct))
            {
                stored.Add((chunk.Id, chunk.Record.ToArray()));
            }

            // Not committed: nothing is left of it.
            var dropped = Guid.NewGuid();
            await using (var import = transfer.BeginImport(dropped, original))
            {
                await import.PutEncodedChunkAsync(stored[0].Id, stored[0].Record, Ct);
            }

            Assert.False(await transfer.ContainsRestorePointAsync(dropped, Ct));

            // Committed: the chunks once (one already there is reused and kept through GC), its files, the manifest under the new id, adjusted.
            var id = Guid.NewGuid();
            await using (var import = transfer.BeginImport(id, original))
            {
                Assert.Equal(id, import.RestorePointId);
                foreach (var (chunk, record) in stored)
                {
                    if (!import.TryReuseChunk(chunk))
                    {
                        Assert.Equal(ChunkPutOutcome.Stored, (await import.PutEncodedChunkAsync(chunk, record, Ct)).Outcome);
                    }
                }

                Assert.True(import.TryReuseChunk(stored[0].Id));
                await repo.CollectGarbageAsync(null, Ct);
                await Assert.ThrowsAsync<InvalidDataException>(() => import.CommitAsync(null, Ct)); // its files are not there yet
                foreach (var file in files.Skip(1))
                {
                    await import.WriteFileAsync(file.Name, file.Content, Ct);
                }

                var info = await import.CommitAsync(m => m with { Vm = m.Vm with { Name = "vm-1 (copied)" } }, Ct);
                Assert.Equal((id, repo.Info.RepositoryId, "vm-1 (copied)"), (info.Manifest.RestorePointId, info.Manifest.RepositoryId, info.Manifest.Vm.Name));
            }

            var verify = await repo.VerifyAsync(id, VerifyDepth.Full, null, Ct);
            Assert.True(verify.Ok, string.Join("; ", verify.Problems));
            await using var reader = await repo.OpenRestorePointAsync(id, Ct);
            Assert.Equal(disk, await RestoreAsync(reader.Chunks, await reader.ReadDiskIndexAsync("0", Ct)));
        }
        finally
        {
            if (Directory.Exists(sourceRoot))
            {
                Directory.Delete(sourceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_copy_comes_in_under_a_new_id_with_only_the_missing_chunks_and_an_interrupted_one_is_resumed()
    {
        var repo = await CreateAsync();
        var target = (IRepositoryTransfer)repo;
        var sourceRoot = Path.Combine(Path.GetTempPath(), "bdfu-copy-source-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var source = await LocalDirectoryRepository.CreateAsync(sourceRoot, Ct, ChunkSize, 3, Time);
            var disk = RandomNumberGenerator.GetBytes(ChunkSize * 12);
            var first = await BackupAsync(source, "vm-1", disk);

            // Interrupted after a few chunks: nothing is committed.
            var copyId = Guid.CreateVersion7();
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                var sent = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RepositoryCopier.CopyRestorePointAsync(
                    source, first, target, copyId, null, null, _ => { if (++sent == 6) { stop.Cancel(); } }, "the first point", "the source", stop.Token));
            }

            Assert.False(await target.ContainsRestorePointAsync(copyId, Ct));

            // Again: what came in before is found and not sent again; the copy is adjusted, verified and reads back.
            var copied = await RepositoryCopier.CopyRestorePointAsync(
                source, first, target, copyId, m => m with { Job = null, Vm = m.Vm with { Name = "vm-1 (copy)" } }, null, null, "the first point", "the source", Ct);
            Assert.False(copied.AlreadyThere);
            Assert.Equal(12, copied.Chunks);
            Assert.True(copied.ReusedChunks > 0, $"reused {copied.ReusedChunks} of {copied.Chunks}");
            await using (var reader = await repo.OpenRestorePointAsync(copyId, Ct))
            {
                Assert.Equal((copyId, "vm-1 (copy)"), (reader.Manifest.RestorePointId, reader.Manifest.Vm.Name));
                Assert.Equal(disk, await RestoreAsync(reader.Chunks, await reader.ReadDiskIndexAsync("0", Ct)));
            }

            // A later point with two changed chunks: only those are sent.
            RandomNumberGenerator.Fill(disk.AsSpan(ChunkSize * 3, ChunkSize * 2));
            var second = await BackupAsync(source, "vm-1", disk);
            var again = await RepositoryCopier.CopyRestorePointAsync(source, second, target, Guid.CreateVersion7(), null, null, null, "the second point", "the source", Ct);
            Assert.Equal((12, 10), (again.Chunks, again.ReusedChunks));

            // The same copy once more (a crash after the commit): it is there already.
            var repeat = await RepositoryCopier.CopyRestorePointAsync(
                source, first, target, copyId, m => m with { Job = null, Vm = m.Vm with { Name = "vm-1 (copy)" } }, null, null, "the first point", "the source", Ct);
            Assert.True(repeat.AlreadyThere);
            Assert.True((await repo.VerifyAsync(copyId, VerifyDepth.Full, null, Ct)).Ok);
        }
        finally
        {
            if (Directory.Exists(sourceRoot))
            {
                Directory.Delete(sourceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_sql_backup_is_written_and_read_back_file_by_file()
    {
        var repo = await CreateAsync();
        var id = Guid.CreateVersion7();
        var log = RandomNumberGenerator.GetBytes((ChunkSize * 2) + 777);
        await using (var writer = await repo.BeginSqlBackupAsync(id, "vm-1", Ct))
        {
            var stored = await writer.WriteFileAsync("0", new MemoryStream(log), Ct);
            await writer.CommitAsync(new SqlBackupManifest
            {
                SqlBackupId = id,
                RepositoryId = repo.Info.RepositoryId,
                CreatedUtc = DateTimeOffset.UtcNow,
                Kind = SqlBackupKind.Log,
                Source = new ManifestSource(HypervisorKind.XenServer, "pool-1", "vm-1", "sql01", null),
                Instance = "SQLEXPRESS",
                ProductVersion = "17.0.1000.7",
                Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
                Files = [SqlBackupObjectTests.Described(stored, "shop")],
            }, Ct);
        }

        await using var reader = await repo.OpenSqlBackupAsync(id, Ct);
        Assert.Equal("shop", Assert.Single(reader.Manifest.Files).Database);
        await using var file = await reader.OpenFileAsync("0", Ct);
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy, Ct);
        Assert.Equal(log, copy.ToArray());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => reader.OpenFileAsync("9", Ct));
    }

    [Fact]
    public async Task A_pinned_restore_point_cannot_be_deleted_and_an_unknown_one_cannot_be_pinned()
    {
        var repo = await CreateAsync();
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 2));
        using (await repo.PinAsync(id, Ct))
        {
            await Assert.ThrowsAsync<RestorePointPinnedException>(() => repo.DeleteRestorePointAsync(id, Ct));
        }

        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await repo.PinAsync(Guid.NewGuid(), Ct));
        await repo.DeleteRestorePointAsync(id, Ct);
        Assert.Null(await repo.TryGetManifestAsync(id, Ct));
    }

    [Fact]
    public async Task A_plan_sums_up_what_it_reads_and_lists_what_is_missing()
    {
        var repo = await CreateAsync();
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 3);
        await BackupAsync(repo, "vm-1", disk);
        var ids = Ids(disk);
        var unknown = ChunkId.Compute(RandomNumberGenerator.GetBytes(ChunkSize));
        var locator = (IChunkLocator)repo;

        var plan = await locator.PlanReadAsync([.. ids, unknown, ChunkId.Zero], Ct);
        Assert.Equal(ids.Count, plan.Count);
        Assert.Equal([unknown], plan.Missing);
        Assert.True(plan.StoredBytes > 0);
        var read = new List<ChunkId>();
        await foreach (var chunk in locator.ReadStoredAsync(plan, Ct))
        {
            read.Add(chunk.Id);
        }

        Assert.Equal(ids.Order().ToList(), read.Order().ToList());
    }

    [Fact]
    public async Task A_writer_disposed_without_commit_leaves_no_restore_point()
    {
        var repo = await CreateAsync();
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 2), commit: false);
        Assert.Null(await repo.TryGetManifestAsync(id, Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => repo.OpenRestorePointAsync(id, Ct));
    }

    [Fact]
    public async Task The_maintenance_view_reports_the_format_and_its_packs()
    {
        var repo = await CreateAsync();
        await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 2));
        var maintenance = Assert.IsAssignableFrom<IRepositoryMaintenance>(repo);
        Assert.Equal(ExpectedFormatVersion, maintenance.FormatVersion);
        Assert.False(maintenance.LooseChunksMayExist);
        Assert.NotNull(await maintenance.GetPackStatsAsync(Ct));
    }

    private static List<ChunkId> Ids(byte[] disk) =>
        [.. Enumerable.Range(0, disk.Length / ChunkSize).Select(i => ChunkId.Compute(disk.AsSpan(i * ChunkSize, ChunkSize)))];

    /// <summary>Backs up <paramref name="disk"/> as disk "0" of a restore point, through the asynchronous members.</summary>
    private static async Task<Guid> BackupAsync(IBackupRepository repo, string vm, byte[] disk, bool commit = true)
    {
        var id = Guid.CreateVersion7();
        await using var writer = await repo.BeginWriteAsync(id, vm, null, Ct);
        var index = ChunkIndex.CreateEmpty(ChunkSize, disk.Length);
        for (var i = 0; i < index.Entries.Length; i++)
        {
            var data = disk.AsMemory(i * ChunkSize, ChunkSize);
            index.Entries[i] = ChunkId.Compute(data.Span);

            // Every other chunk arrives compressed by its sender, as from a data mover elsewhere.
            if (i % 2 == 0)
            {
                await writer.PutChunkAsync(index.Entries[i], data, Ct);
            }
            else
            {
                var (record, length) = ChunkCodec.Encode(data.Span, 3);
                await writer.PutEncodedChunkAsync(index.Entries[i], record.AsMemory(0, length), Ct);
            }
        }

        var indexRef = await writer.WriteDiskIndexAsync("0", index, Ct);
        var blob = await writer.WriteBlobAsync("vm-metadata", "test", new MemoryStream("metadata"u8.ToArray()), Ct);
        if (commit)
        {
            await writer.CommitAsync(Manifest(repo, id, vm, disk.Length, indexRef, blob), Ct);
        }

        return id;
    }

    private static RestorePointManifest Manifest(IBackupRepository repo, Guid id, string vm, long capacity, ManifestIndexRef index, ManifestBlob metadata) => new()
    {
        RestorePointId = id,
        RepositoryId = repo.Info.RepositoryId,
        CreatedUtc = DateTimeOffset.UtcNow,
        Kind = RestorePointKind.Full,
        Source = new ManifestSource(HypervisorKind.XenServer, "pool", vm, vm, null),
        Vm = new VmDescriptor { VmId = vm, Name = vm },
        Metadata = metadata,
        Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
        Disks = [new ManifestDisk { Key = "0", SourceDiskId = "disk", Name = "disk", CapacityBytes = capacity, Index = index, Stats = new DiskBackupStats() }],
    };

    private static async Task<byte[]> RestoreAsync(IChunkReader chunks, ChunkIndex index)
    {
        var disk = new byte[index.DiskSize];
        for (var i = 0; i < index.Entries.Length; i++)
        {
            if (!index.Entries[i].IsZero)
            {
                await chunks.ReadAsync(index.Entries[i], disk.AsMemory(i * index.ChunkSize, index.ChunkSize), Ct);
            }
        }

        return disk;
    }
}

/// <summary>The contract for the directory repository (pack format), opened in this process.</summary>
public sealed class LocalRepositoryContractTests : RepositoryContractTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private LocalDirectoryRepository? _repository;

    protected override async Task<IBackupRepository> CreateAsync() =>
        _repository = await LocalDirectoryRepository.CreateAsync(_root, TestContext.Current.CancellationToken, ChunkSize, 3, Time, 4 * (ChunkSize + 1024));

    public override async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

/// <summary>The contract for an encrypted directory repository (spec 2026-12-09-2316).</summary>
public sealed class EncryptedLocalRepositoryContractTests : RepositoryContractTests
{
    protected override int ExpectedFormatVersion => 3;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private LocalDirectoryRepository? _repository;

    protected override async Task<IBackupRepository> CreateAsync() =>
        _repository = await LocalDirectoryRepository.CreateAsync(
            _root, TestContext.Current.CancellationToken, ChunkSize, 3, Time, 4 * (ChunkSize + 1024), TestEncryption.NewSetup());

    public override async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

/// <summary>
/// The contract for a repository on another host: the directory repository behind a <see cref="Remote.RepositoryHost"/>,
/// reached through <see cref="Remote.RemoteRepository"/> over two in-memory WebSocket lanes, as the server reaches a proxy's.
/// </summary>
public class RemoteRepositoryContractTests : RepositoryContractTests
{
    /// <summary>The key the repository is created and opened with; null: not encrypted.</summary>
    protected virtual Remote.RepositoryKeyArgs? Encryption => null;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _stop = new();
    private Remote.RepositoryHost? _host;
    private Remote.RepositoryCaller? _caller;
    private Task? _serving;

    protected override async Task<IBackupRepository> CreateAsync()
    {
        var hostSide = new List<Remote.RepositoryLane>();
        var callerSide = new List<Remote.RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            hostSide.Add(new Remote.RepositoryLane(a));
            callerSide.Add(new Remote.RepositoryLane(b));
        }

        _host = new Remote.RepositoryHost(Time);
        _serving = _host.ServeAsync(hostSide, _stop.Token);
        _caller = new Remote.RepositoryCaller(callerSide, "test host");
        var id = Guid.NewGuid();
        var created = await _caller.CallAsync<Remote.OpenedRepository>(
            Remote.RepoOp.Create, new Remote.CreateArgs(id, _root, ChunkSize, 3, 4 * (ChunkSize + 1024), Encryption: Encryption), TestContext.Current.CancellationToken);
        Assert.Equal(Encryption?.Fingerprint, created.EncryptionFingerprint);
        var repository = new Remote.RemoteRepository(id, _root, created.RepositoryUuid, () => _caller, "test host", encryption: Encryption);
        await repository.EnsureOpenAsync(TestContext.Current.CancellationToken);
        return repository;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_caller is not null)
        {
            await _caller.DisposeAsync();
        }

        await _stop.CancelAsync();
        if (_serving is not null)
        {
            try
            {
                await _serving;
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
}

/// <summary>The contract for an encrypted repository on another host: its key travels with create and open (spec 2026-12-09-2316).</summary>
public sealed class EncryptedRemoteRepositoryContractTests : RemoteRepositoryContractTests
{
    private readonly Remote.RepositoryKeyArgs _encryption = Remote.RepositoryKeyArgs.From(TestEncryption.NewSetup());

    protected override int ExpectedFormatVersion => 3;

    protected override Remote.RepositoryKeyArgs? Encryption => _encryption;
}

/// <summary>Two connected WebSockets in memory (each side reads what the other writes).</summary>
internal static class InMemoryWebSockets
{
    public static (System.Net.WebSockets.WebSocket Server, System.Net.WebSockets.WebSocket Client) Pair()
    {
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        var server = System.Net.WebSockets.WebSocket.CreateFromStream(
            new Duplex(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true, KeepAliveInterval = Timeout.InfiniteTimeSpan });
        var client = System.Net.WebSockets.WebSocket.CreateFromStream(
            new Duplex(toClient.Reader.AsStream(), toServer.Writer.AsStream()), new System.Net.WebSockets.WebSocketCreationOptions { IsServer = false, KeepAliveInterval = Timeout.InfiniteTimeSpan });
        return (server, client);
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => write.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The contract for a repository on object storage (spec 2026-11-27-0924): the directory repository as the local cache
/// of an object store, here one in memory.
/// </summary>
public sealed class ObjectStoreRepositoryContractTests : RepositoryContractTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private LocalDirectoryRepository? _repository;

    protected override async Task<IBackupRepository> CreateAsync() =>
        _repository = await ObjectStoreRepository.CreateAsync(
            new Testing.ObjectStores.FakeObjectStore(Time), _root, new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "contract tests" }, TestContext.Current.CancellationToken,
            ChunkSize, 3, Time, 4 * (ChunkSize + 1024));

    public override async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

/// <summary>The contract for an encrypted repository on object storage (spec 2026-12-09-2316), the store in memory.</summary>
public sealed class EncryptedObjectStoreRepositoryContractTests : RepositoryContractTests
{
    protected override int ExpectedFormatVersion => 3;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private LocalDirectoryRepository? _repository;

    protected override async Task<IBackupRepository> CreateAsync() =>
        _repository = await ObjectStoreRepository.CreateAsync(
            new Testing.ObjectStores.FakeObjectStore(Time), _root, new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "contract tests" }, TestContext.Current.CancellationToken,
            ChunkSize, 3, Time, 4 * (ChunkSize + 1024), TestEncryption.NewSetup());

    public override async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
