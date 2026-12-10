using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Crypto;
using Microsoft.Extensions.Time.Testing;
using static Backdafuckup.Storage.Tests.LocalDirectoryRepositoryTests;

namespace Backdafuckup.Storage.Tests;

/// <summary>Encryption at rest (spec 2026-12-09-2316): the cipher, and what an encrypted repository keeps and shows.</summary>
[Trait("Category", "Unit")]
public sealed class RepositoryEncryptionTests : IDisposable
{
    private const long SmallPacks = 4 * (ChunkSize + 1024);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-encryption-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));

    public void Dispose()
    {
        foreach (var root in new[] { _root, _root + "-plain", _root + "-back" })
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---- The cipher ----

    [Fact]
    public void Keys_and_names_are_fixed_by_the_format()
    {
        // Known answers: a change here makes existing repositories unreadable.
        var kek = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var repositoryId = Guid.Parse("0193a5b0-0000-7000-8000-000000000001");
        using var key = RepositoryKey.FromKek(kek, repositoryId);
        using var cipher = new RepositoryCipher(key);
        var plain = ChunkId.Compute("chunk"u8);

        var objectId = Guid.Parse("0193a5b0-0000-7000-8000-000000000002");
        Assert.Equal(
            $"{KnownName} {KnownStorageId} {KnownFileName}",
            $"{cipher.ObjectName(objectId)} {cipher.StorageId(plain).ToHex()} {cipher.FileName(objectId, "disk-0.idx")}");
    }

    private const string KnownName = "b0404248577c56f236b6659a3f8be54e";
    private const string KnownStorageId = "0e30cb936176fd5ea7171a233590e18e780c67dcd8b502a5ddb06b3e7bba8a40";
    private const string KnownFileName = "caf2a2724b5745bfd77bdc8bbc59a7df";

    [Fact]
    public void Chunk_ids_are_keyed_per_repository_and_the_zero_chunk_stays_zero()
    {
        using var a = new RepositoryCipher(NewKey());
        using var b = new RepositoryCipher(NewKey());
        var id = ChunkId.Compute(RandomNumberGenerator.GetBytes(100));

        Assert.Equal(a.StorageId(id), a.StorageId(id));
        Assert.NotEqual(id, a.StorageId(id));
        Assert.NotEqual(a.StorageId(id), b.StorageId(id));
        Assert.True(a.StorageId(ChunkId.Zero).IsZero);
    }

    [Fact]
    public void A_sealed_record_opens_to_the_plain_record_and_any_change_is_detected()
    {
        using var cipher = new RepositoryCipher(NewKey());
        var data = RandomNumberGenerator.GetBytes(5000);
        var id = ChunkId.Compute(data);
        var storageId = cipher.StorageId(id);
        var (buffer, length) = ChunkCodec.Encode(data, 3);
        var record = buffer.AsSpan(0, length).ToArray();
        var sealedRecord = new byte[length + RepositoryCipher.RecordOverhead];
        Assert.Equal(sealedRecord.Length, cipher.SealRecord(storageId, record, sealedRecord));

        var opened = new byte[sealedRecord.Length];
        Assert.Equal(record, opened.AsSpan(0, cipher.OpenRecord(id, storageId, sealedRecord, opened)).ToArray());

        // The stored header: the encrypted flag, codec none, the raw length; the payload is not the plain record.
        var (codec, raw, payload) = ChunkCodec.ReadStoredHeader(id, sealedRecord, encrypted: true);
        Assert.Equal((ChunkCodec.CodecNone, data.Length, sealedRecord.Length - ChunkCodec.HeaderSize), (codec, raw, payload));
        Assert.Throws<ChunkCorruptException>(() => ChunkCodec.ReadHeader(id, sealedRecord));
        Assert.False(sealedRecord.AsSpan().IndexOf(record.AsSpan(ChunkCodec.HeaderSize, 64)) >= 0);

        // Sealing twice gives other bytes (a random nonce).
        var again = new byte[sealedRecord.Length];
        cipher.SealRecord(storageId, record, again);
        Assert.NotEqual(sealedRecord, again);

        // One flipped bit anywhere (header, nonce, ciphertext, tag), or another id, and it does not open.
        foreach (var position in new[] { 7, 15, 20, 40, sealedRecord.Length / 2, sealedRecord.Length - 1 })
        {
            var damaged = (byte[])sealedRecord.Clone();
            damaged[position] ^= 0x01;
            Assert.Throws<ChunkCorruptException>(() => cipher.OpenRecord(id, storageId, damaged, opened));
        }

        Assert.Throws<ChunkCorruptException>(() => cipher.OpenRecord(id, cipher.StorageId(ChunkId.Compute("other"u8)), sealedRecord, opened));
        using var other = new RepositoryCipher(NewKey());
        Assert.Throws<ChunkCorruptException>(() => other.OpenRecord(id, storageId, sealedRecord, opened));
    }

    [Fact]
    public void A_sealed_file_is_bound_to_its_place_and_detects_changes_and_truncation()
    {
        using var cipher = new RepositoryCipher(NewKey());
        var content = Encoding.UTF8.GetBytes("{\"vm\":\"secret machine\"}");
        var sealedFile = cipher.SealFile("restore-points/1/manifest.json", content);

        Assert.Equal(content, cipher.OpenFile("restore-points/1/manifest.json", sealedFile));
        Assert.Equal(content.Length + RepositoryCipher.FileOverhead, sealedFile.Length);
        Assert.Equal(-1, sealedFile.AsSpan().IndexOf("secret"u8));
        Assert.Throws<InvalidDataException>(() => cipher.OpenFile("restore-points/2/manifest.json", sealedFile));
        Assert.Throws<InvalidDataException>(() => cipher.OpenFile("restore-points/1/manifest.json", sealedFile[..^1]));
        foreach (var position in new[] { 0, 4, 10, 50, sealedFile.Length - 1 })
        {
            var damaged = (byte[])sealedFile.Clone();
            damaged[position] ^= 0x01;
            Assert.Throws<InvalidDataException>(() => cipher.OpenFile("restore-points/1/manifest.json", damaged));
        }

        using var other = new RepositoryCipher(NewKey());
        Assert.Throws<InvalidDataException>(() => other.OpenFile("restore-points/1/manifest.json", sealedFile));
    }

    [Fact]
    public void Object_names_hide_the_id_and_lead_back_to_it()
    {
        using var cipher = new RepositoryCipher(NewKey());
        var id = Guid.CreateVersion7();
        var name = cipher.ObjectName(id);

        Assert.Equal(32, name.Length);
        Assert.DoesNotContain(id.ToString("N")[..12], name, StringComparison.Ordinal);
        Assert.True(cipher.TryParseObjectName(name, out var back));
        Assert.Equal(id, back);
        Assert.False(cipher.TryParseObjectName($"20261209T120000Z_{id:N}", out _));
        Assert.NotEqual(cipher.FileName(id, "disk-0.idx"), cipher.FileName(Guid.CreateVersion7(), "disk-0.idx"));
        Assert.Equal(cipher.FileName(id, "disk-0.idx"), cipher.FileName(id, "disk-0.idx"));
    }

    // ---- The repository ----

    [Fact]
    public async Task Nothing_under_the_root_shows_names_times_ids_or_contents()
    {
        const string machine = "secret-machine-name";
        var disk = RandomDisk(6);
        var setup = TestEncryption.NewSetup();
        var ids = new List<ChunkId>();
        await using (var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, _time, SmallPacks, setup))
        {
            var (rpId, _) = await BackupAsync(repo, machine, disk);
            ids.AddRange(await repo.ListRestorePointChunksAsync(rpId, Ct));
            Assert.True(repo.IsEncrypted);
        }

        var needles = Needles(machine, disk, 6, ids);
        foreach (var path in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(_root, path);
            AssertNameShowsNothing(relative, machine);
            if (File.Exists(path) && Path.GetFileName(path) != LocalDirectoryRepository.DescriptorFileName)
            {
                AssertShowsNothing(relative, await File.ReadAllBytesAsync(path, Ct), needles);
            }
        }

        // repo.json names the key and how to derive it, nothing more.
        var descriptor = await File.ReadAllTextAsync(Path.Combine(_root, LocalDirectoryRepository.DescriptorFileName), Ct);
        Assert.Contains(TestEncryption.Fingerprint, descriptor, StringComparison.Ordinal);
        Assert.Contains("encryption-v1", descriptor, StringComparison.Ordinal);
        Assert.DoesNotContain(machine, descriptor, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_provider_sees_only_opaque_names_and_sealed_bytes_and_the_bucket_with_the_key_is_enough_to_read_it_again()
    {
        const string machine = "secret-machine-name";
        const string server = "SECRET-BACKUP-HOST";
        var disk = RandomDisk(6);
        var store = new Testing.ObjectStores.FakeObjectStore(_time);
        var kek = RandomNumberGenerator.GetBytes(32);
        var ids = new List<ChunkId>();
        Guid rpId;
        var owner = Guid.NewGuid();
        await using (var repo = await ObjectStoreRepository.CreateAsync(
                         store, _root, new ObjectStoreOptions { OwnerId = owner, OwnerName = $"backup server {server}" }, Ct, ChunkSize, 3, _time, SmallPacks, TestEncryption.NewSetup(kek)))
        {
            (rpId, _) = await BackupAsync(repo, machine, disk);
            ids.AddRange(await repo.ListRestorePointChunksAsync(rpId, Ct));

            // While it is open its lease is there too: it names the installation by a part of its id, not its machine.
            var lease = System.Text.Encoding.UTF8.GetString(store.Get("owner.json"));
            Assert.DoesNotContain(server, lease, StringComparison.Ordinal);
            Assert.Contains(ObjectStoreRepository.AnonymousOwner(owner), lease, StringComparison.Ordinal);
            foreach (var key in store.Keys)
            {
                Assert.True(store.Get(key).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(server)) < 0, $"{key} names the backup server.");
            }
        }

        var needles = Needles(machine, disk, 6, ids);
        Assert.NotEmpty(store.Keys);
        foreach (var key in store.Keys)
        {
            AssertNameShowsNothing(key, machine);
            if (key != LocalDirectoryRepository.DescriptorFileName && !key.EndsWith("/" + LocalDirectoryRepository.DescriptorFileName, StringComparison.Ordinal))
            {
                AssertShowsNothing(key, store.Get(key), needles);
            }
        }

        // Another server with an empty cache: without the key it does not open; with it, everything reads back.
        var cache = _root + "-back";
        await Assert.ThrowsAsync<RepositoryKeyRequiredException>(() => ObjectStoreRepository.OpenAsync(
            store.Reopen(), cache, new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "second" }, Ct, _time));
        var descriptor = await LocalDirectoryRepository.ReadDescriptorAsync(_root, Ct);
        using var repositoryKey = RepositoryKey.FromKek(kek, descriptor.RepositoryId);
        await using var again = await ObjectStoreRepository.OpenAsync(
            store.Reopen(), cache, new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "second", TakeOver = true }, Ct, _time, repositoryKey);
        var verify = await again.VerifyAsync(rpId, VerifyDepth.Full, null, Ct);
        Assert.True(verify.Ok, string.Join("; ", verify.Problems));
        var names = new List<string>();
        await foreach (var info in again.ListRestorePointsAsync(Ct))
        {
            names.Add(info.Manifest.Source.VmName);
        }

        Assert.Equal([machine], names);
    }

    private static List<(string What, byte[] Bytes)> Needles(string machine, byte[] disk, int chunks, IEnumerable<ChunkId> ids)
    {
        var needles = new List<(string What, byte[] Bytes)>
        {
            ("the machine's name", Encoding.UTF8.GetBytes(machine)),
            ("the disk's file name", "disk-0"u8.ToArray()),
            ("the blob's name", "vm-metadata"u8.ToArray()),
            ("the blob's content", "metadata"u8.ToArray()),
            ("a year", Encoding.ASCII.GetBytes(DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-")),
        };

        foreach (var id in ids)
        {
            var bytes = new byte[ChunkId.Size];
            id.WriteTo(bytes);
            needles.Add(($"the plain id {id}", bytes));
        }

        for (var c = 0; c < chunks; c++)
        {
            needles.Add(($"content of chunk {c}", disk.AsSpan(c * ChunkSize, 48).ToArray()));
        }

        return needles;
    }

    private static void AssertNameShowsNothing(string name, string machine)
    {
        Assert.DoesNotContain(machine, name, StringComparison.Ordinal);
        Assert.DoesNotContain("disk-0", name, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\d{8}T\d{6}Z", name);
    }

    private static void AssertShowsNothing(string where, byte[] content, List<(string What, byte[] Bytes)> needles)
    {
        foreach (var (what, bytes) in needles)
        {
            Assert.True(content.AsSpan().IndexOf(bytes) < 0, $"{where} shows {what}.");
        }
    }

    [Fact]
    public async Task Without_its_key_or_with_another_one_an_encrypted_repository_does_not_open()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var setup = TestEncryption.NewSetup(kek);
        await using (await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, _time, SmallPacks, setup))
        {
        }

        var required = await Assert.ThrowsAsync<RepositoryKeyRequiredException>(() => LocalDirectoryRepository.OpenAsync(_root, Ct, _time));
        Assert.Equal(TestEncryption.Fingerprint, required.Encryption.Fingerprint);
        Assert.Equal(setup.RepositoryId, required.RepositoryId);
        Assert.Equal("argon2id", (await LocalDirectoryRepository.ReadDescriptorAsync(_root, Ct)).Encryption!.Kdf);

        using var wrong = RepositoryKey.FromKek(RandomNumberGenerator.GetBytes(32), setup.RepositoryId);
        await Assert.ThrowsAsync<RepositoryKeyMismatchException>(() => LocalDirectoryRepository.OpenAsync(_root, Ct, _time, wrong));

        // The right KEK derives the right key again, so the KEK is all a new server needs.
        using var again = RepositoryKey.FromKek(kek, setup.RepositoryId);
        await using (await LocalDirectoryRepository.OpenAsync(_root, Ct, _time, again))
        {
        }

        // A changed repo.json (here its chunk size) is told apart from damaged data.
        var path = Path.Combine(_root, LocalDirectoryRepository.DescriptorFileName);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
        json["chunkSize"] = ChunkSize * 2;
        await File.WriteAllTextAsync(path, json.ToJsonString(), Ct);
        await Assert.ThrowsAsync<RepositoryKeyMismatchException>(() => LocalDirectoryRepository.OpenAsync(_root, Ct, _time, again));
    }

    [Fact]
    public async Task Restore_points_go_from_a_plain_into_an_encrypted_repository_and_back_unchanged()
    {
        var disk = RandomDisk(7);
        await using var plain = await LocalDirectoryRepository.CreateAsync(_root + "-plain", Ct, ChunkSize, 3, _time, SmallPacks);
        await using var encrypted = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, _time, SmallPacks, TestEncryption.NewSetup());
        await using var back = await LocalDirectoryRepository.CreateAsync(_root + "-back", Ct, ChunkSize, 3, _time, SmallPacks);
        var (rpId, _) = await BackupAsync(plain, "vm-1", disk);

        await CopyAsync(plain, encrypted, rpId);
        await CopyAsync(encrypted, back, rpId);

        foreach (var repo in new[] { encrypted, back })
        {
            Assert.True((await repo.VerifyAsync(rpId, VerifyDepth.Full, null, Ct)).Ok);
            await using var reader = await repo.OpenRestorePointAsync(rpId, Ct);
            Assert.Equal(disk, await RestoreAsync(reader.Chunks, await reader.ReadDiskIndexAsync("0", Ct)));
            Assert.Equal("metadata", new StreamReader(await reader.OpenBlobAsync(reader.Manifest.Metadata!, Ct)).ReadToEnd());
        }

        // What comes back out is byte for byte what went in (the exchange form), but for the repository it names.
        var original = await plain.ReadRestorePointFilesAsync(rpId, Ct);
        var returned = await back.ReadRestorePointFilesAsync(rpId, Ct);
        Assert.Equal(original.Select(f => f.Name), returned.Select(f => f.Name));
        Assert.Equal(original.Skip(1).Select(f => Convert.ToHexString(f.Content)), returned.Skip(1).Select(f => Convert.ToHexString(f.Content)));
    }

    [Fact]
    public async Task Garbage_collection_moves_sealed_records_without_opening_them()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, _time, SmallPacks, TestEncryption.NewSetup());
        repo.RepackUnusedPercent = 1;
        // Two chunks of the kept restore point lie in a pack with two that only the deleted one uses: GC repacks them.
        var keep = RandomDisk(3);
        var (gone, _) = await BackupAsync(repo, "vm-2", [.. keep.AsSpan(0, 2 * ChunkSize), .. RandomDisk(2)]);
        var (kept, _) = await BackupAsync(repo, "vm-1", keep);
        var keptIds = await repo.ListRestorePointChunksAsync(kept, Ct);
        var before = keptIds.Select(id => StoredRecord(repo, id)).ToList();

        await repo.DeleteRestorePointAsync(gone, Ct);
        var gc = await repo.CollectGarbageAsync(null, Ct);

        Assert.True(gc.BytesRepacked > 0);
        Assert.Equal(2, gc.DeletedChunks);
        Assert.True((await repo.VerifyAsync(kept, VerifyDepth.Full, null, Ct)).Ok);
        Assert.Equal(before, keptIds.Select(id => StoredRecord(repo, id)).ToList());
    }

    [Fact]
    public async Task An_unsealed_encrypted_pack_is_salvaged_record_by_record_against_its_keyed_ids()
    {
        var disk = RandomDisk(3);
        var setup = TestEncryption.NewSetup();
        Guid id;
        await using (var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, _time, 64L * ChunkSize, setup))
        {
            (id, _) = await BackupAsync(repo, "vm-1", disk);
        }

        var sealedPack = Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "packs"), "*.pack", SearchOption.AllDirectories));
        byte[] records;
        using (var handle = File.OpenHandle(sealedPack))
        {
            var entries = PackFormat.ReadTrailer(handle, sealedPack);
            records = new byte[entries.Max(e => (long)e.Offset + e.StoredLength)];
            PackFormat.ReadExactly(handle, records, 0, sealedPack);
        }

        // As a crash leaves it: in incoming/, no trailer, the last record cut off.
        var orphan = Path.Combine(_root, "incoming", Guid.NewGuid().ToString("N") + ".pack");
        await File.WriteAllBytesAsync(orphan, [.. records, .. RandomNumberGenerator.GetBytes(48)], Ct);
        File.Delete(sealedPack);

        await using var reopened = await LocalDirectoryRepository.OpenAsync(_root, Ct, _time, setup.Key);
        Assert.Contains(reopened.OpenReport, r => r.Contains(": 3 complete chunk(s)", StringComparison.Ordinal));
        await using var reader = await reopened.OpenRestorePointAsync(id, Ct);
        Assert.Equal(disk, await RestoreAsync(reader.Chunks, await reader.ReadDiskIndexAsync("0", Ct)));
    }

    private static string StoredRecord(LocalDirectoryRepository repo, ChunkId id)
    {
        Assert.True(repo.Packs!.TryLocate(repo.StorageId(id), out var location));
        var buffer = new byte[location.StoredLength];
        repo.Packs.ReadStored(location, buffer);
        return Convert.ToHexString(buffer);
    }

    private static async Task CopyAsync(LocalDirectoryRepository source, LocalDirectoryRepository target, Guid rpId)
    {
        var files = await source.ReadRestorePointFilesAsync(rpId, Ct);
        var ids = await source.ListRestorePointChunksAsync(rpId, Ct);
        var original = System.Text.Json.JsonSerializer.Deserialize(files[0].Content, CoreJsonContext.Default.RestorePointManifest)!;
        await using var import = target.BeginImport(rpId, original);
        await foreach (var chunk in ((IChunkLocator)source).ReadStoredAsync(((IChunkLocator)source).PlanRead(ids), Ct))
        {
            await import.PutEncodedChunkAsync(chunk.Id, chunk.Record.ToArray(), Ct);
        }

        foreach (var file in files.Skip(1))
        {
            await import.WriteFileAsync(file.Name, file.Content, Ct);
        }

        await import.CommitAsync(null, Ct);
    }

    private static RepositoryKey NewKey() => new(RandomNumberGenerator.GetBytes(RepositoryKey.Size));
}
