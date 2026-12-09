using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Crypto;

/// <summary>
/// The key of one encrypted repository (its master key), derived from a key encryption key (KEK) and the repository's
/// id. This is what travels to a proxy that holds the repository, never the KEK. <see cref="ToString"/> never shows it.
/// </summary>
public sealed class RepositoryKey : IDisposable
{
    public const int Size = 32;
    private const string Purpose = "bdfu-repo-v1";
    private readonly byte[] _key;

    public RepositoryKey(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != Size)
        {
            throw new ArgumentException($"A repository key has {Size} bytes, not {masterKey.Length}.", nameof(masterKey));
        }

        _key = masterKey.ToArray();
    }

    /// <summary>The repository key that <paramref name="kek"/> gives the repository <paramref name="repositoryId"/>.</summary>
    public static RepositoryKey FromKek(ReadOnlySpan<byte> kek, Guid repositoryId)
    {
        Span<byte> salt = stackalloc byte[16];
        repositoryId.TryWriteBytes(salt, bigEndian: true, out _);
        Span<byte> key = stackalloc byte[Size];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, kek, key, salt, Encoding.ASCII.GetBytes(Purpose));
        var result = new RepositoryKey(key);
        CryptographicOperations.ZeroMemory(key);
        return result;
    }

    /// <summary>A copy of the key bytes, to send to a proxy over its TLS connection.</summary>
    public byte[] Export() => (byte[])_key.Clone();

    internal ReadOnlySpan<byte> Bytes => _key;

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);

    public override string ToString() => "RepositoryKey(hidden)";
}

/// <summary>
/// Encryption at rest of one repository (spec 2026-12-09-2316). Every key is derived from the repository key with
/// HKDF-SHA256:
/// <list type="bullet">
/// <item>chunk ids are stored keyed, HMAC-SHA256 of the plain id under the id key, so that nobody without the key can
/// tell whether a known content is in the repository;</item>
/// <item>a stored chunk record is the chunk's plain <c>BDCK</c> record sealed with AES-256-GCM under a key of its own
/// (HKDF of the data key and the keyed id) and a random nonce; its outer header has flag bit 0 set
/// (<see cref="SealRecord"/>);</item>
/// <item>manifests, indexes and blobs are whole files sealed with AES-256-GCM under a key from a random salt
/// (<see cref="SealFile"/>), bound to the object and the name they belong to;</item>
/// <item>object directories are named by their id encrypted with the name key (one AES block), files in them by an
/// HMAC of their name, so names reveal neither machines nor times.</item>
/// </list>
/// </summary>
internal sealed class RepositoryCipher : IDisposable
{
    public const ushort EncryptedFlag = 1;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>Bytes a sealed record has more than the plain record: its outer header, nonce and tag.</summary>
    public const int RecordOverhead = ChunkCodec.HeaderSize + NonceSize + TagSize;

    public const int FileHeaderSize = 4 + 4 + 32 + NonceSize;
    public const int FileOverhead = FileHeaderSize + TagSize;

    private static readonly uint FileMagic = BinaryPrimitives.ReadUInt32BigEndian("BDEF"u8);
    private static readonly uint RecordMagic = BinaryPrimitives.ReadUInt32BigEndian("BDCK"u8);
    private readonly byte[] _idKey = new byte[32];
    private readonly byte[] _dataKey = new byte[32];
    private readonly byte[] _fileKey = new byte[32];
    private readonly byte[] _nameKey = new byte[32];
    private readonly byte[] _checkKey = new byte[32];
    private readonly Aes _names;

    public RepositoryCipher(RepositoryKey key)
    {
        HKDF.Expand(HashAlgorithmName.SHA256, key.Bytes, _idKey, "bdfu-repo-v1 id"u8);
        HKDF.Expand(HashAlgorithmName.SHA256, key.Bytes, _dataKey, "bdfu-repo-v1 data"u8);
        HKDF.Expand(HashAlgorithmName.SHA256, key.Bytes, _fileKey, "bdfu-repo-v1 file"u8);
        HKDF.Expand(HashAlgorithmName.SHA256, key.Bytes, _nameKey, "bdfu-repo-v1 name"u8);
        HKDF.Expand(HashAlgorithmName.SHA256, key.Bytes, _checkKey, "bdfu-repo-v1 check"u8);
        _names = Aes.Create();
        _names.Key = _nameKey;
    }

    // ---- Chunk ids ----

    /// <summary>The id a chunk is stored under: HMAC-SHA256 of its plain id; the zero chunk stays zero.</summary>
    public ChunkId StorageId(ChunkId id)
    {
        if (id.IsZero)
        {
            return id;
        }

        Span<byte> plain = stackalloc byte[ChunkId.Size];
        Span<byte> keyed = stackalloc byte[ChunkId.Size];
        id.WriteTo(plain);
        HMACSHA256.HashData(_idKey, plain, keyed);
        return ChunkId.FromBytes(keyed);
    }

    // ---- Chunk records ----

    /// <summary>
    /// Seals a plain <c>BDCK</c> record into <paramref name="destination"/> (at least <see cref="RecordOverhead"/> bytes
    /// longer); returns the sealed length. The outer header keeps the raw length (the index has it anyway), codec 0
    /// and flag bit 0; its payload is the nonce, the sealed plain record and the tag.
    /// </summary>
    public int SealRecord(ChunkId storageId, ReadOnlySpan<byte> record, Span<byte> destination)
    {
        var length = RecordOverhead + record.Length;
        if (destination.Length < length)
        {
            throw new ArgumentException($"The destination holds {destination.Length} bytes; the sealed record needs {length}.", nameof(destination));
        }

        var raw = BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
        var header = destination[..ChunkCodec.HeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(header, RecordMagic);
        header[4] = ChunkCodec.Version;
        header[5] = ChunkCodec.CodecNone;
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], EncryptedFlag);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], raw);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..], (uint)(length - ChunkCodec.HeaderSize));
        var nonce = destination.Slice(ChunkCodec.HeaderSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        Span<byte> associated = stackalloc byte[ChunkId.Size + ChunkCodec.HeaderSize];
        storageId.WriteTo(associated);
        header.CopyTo(associated[ChunkId.Size..]);
        using var aes = RecordAes(storageId);
        aes.Encrypt(nonce, record, destination.Slice(ChunkCodec.HeaderSize + NonceSize, record.Length), destination.Slice(length - TagSize, TagSize), associated);
        return length;
    }

    /// <summary>
    /// Opens a sealed record into <paramref name="destination"/>; returns the plain record's length. A record that was
    /// changed, belongs to another id or another repository throws <see cref="ChunkCorruptException"/>.
    /// </summary>
    public int OpenRecord(ChunkId id, ChunkId storageId, ReadOnlySpan<byte> stored, Span<byte> destination)
    {
        if (stored.Length < RecordOverhead || BinaryPrimitives.ReadUInt32BigEndian(stored) != RecordMagic
            || BinaryPrimitives.ReadUInt16BigEndian(stored[6..]) != EncryptedFlag
            || BinaryPrimitives.ReadUInt32BigEndian(stored[12..]) != stored.Length - ChunkCodec.HeaderSize)
        {
            throw new ChunkCorruptException(id, "not an encrypted record of this repository (bad header)");
        }

        var length = stored.Length - RecordOverhead;
        if (destination.Length < length)
        {
            throw new ArgumentException($"The destination holds {destination.Length} bytes; the record has {length}.", nameof(destination));
        }

        Span<byte> associated = stackalloc byte[ChunkId.Size + ChunkCodec.HeaderSize];
        storageId.WriteTo(associated);
        stored[..ChunkCodec.HeaderSize].CopyTo(associated[ChunkId.Size..]);
        using var aes = RecordAes(storageId);
        try
        {
            aes.Decrypt(
                stored.Slice(ChunkCodec.HeaderSize, NonceSize),
                stored.Slice(ChunkCodec.HeaderSize + NonceSize, length),
                stored[^TagSize..],
                destination[..length],
                associated);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new ChunkCorruptException(id, "the encrypted record does not authenticate (changed, or not of this repository)");
        }

        return length;
    }

    // ---- Files ----

    /// <summary>
    /// Seals a whole file (<c>BDEF</c>): "BDEF", version 1, 3 reserved, a random salt (32), the nonce, the ciphertext and
    /// the tag. The key comes from the file key and the salt; <paramref name="context"/> (area, object, name) is
    /// authenticated with it, so a file cannot be swapped for another one of the repository.
    /// </summary>
    public byte[] SealFile(string context, ReadOnlySpan<byte> plain)
    {
        var result = new byte[FileOverhead + plain.Length];
        var header = result.AsSpan(0, FileHeaderSize);
        BinaryPrimitives.WriteUInt32BigEndian(header, FileMagic);
        header[4] = 1;
        RandomNumberGenerator.Fill(header.Slice(8, 32 + NonceSize));
        using var aes = FileAes(header.Slice(8, 32));
        aes.Encrypt(header[^NonceSize..], plain, result.AsSpan(FileHeaderSize, plain.Length), result.AsSpan(FileHeaderSize + plain.Length), FileAssociatedData(header, context));
        return result;
    }

    /// <summary>Opens a file sealed by <see cref="SealFile"/>; throws <see cref="InvalidDataException"/> if it does not authenticate.</summary>
    public byte[] OpenFile(string context, ReadOnlySpan<byte> sealedFile)
    {
        if (sealedFile.Length < FileOverhead || BinaryPrimitives.ReadUInt32BigEndian(sealedFile) != FileMagic)
        {
            throw new InvalidDataException($"'{context}' is not an encrypted file of this repository (bad header).");
        }

        if (sealedFile[4] != 1)
        {
            throw new InvalidDataException($"'{context}' is encrypted in version {sealedFile[4]}, which this version does not know.");
        }

        var header = sealedFile[..FileHeaderSize];
        var plain = new byte[sealedFile.Length - FileOverhead];
        using var aes = FileAes(header.Slice(8, 32));
        try
        {
            aes.Decrypt(header[^NonceSize..], sealedFile.Slice(FileHeaderSize, plain.Length), sealedFile[^TagSize..], plain, FileAssociatedData(header, context));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException($"'{context}' does not authenticate: it was changed, or it belongs to another repository or place.");
        }

        return plain;
    }

    // ---- Names ----

    /// <summary>The directory name of an object (restore point or SQL backup): its id encrypted, 32 hex digits.</summary>
    public string ObjectName(Guid id)
    {
        Span<byte> block = stackalloc byte[16];
        id.TryWriteBytes(block, bigEndian: true, out _);
        Span<byte> name = stackalloc byte[16];
        lock (_names)
        {
            _names.EncryptEcb(block, name, PaddingMode.None);
        }

        return Convert.ToHexStringLower(name);
    }

    /// <summary>The object id behind a directory name of <see cref="ObjectName"/>.</summary>
    public bool TryParseObjectName(string name, out Guid id)
    {
        id = Guid.Empty;
        if (name.Length != 32)
        {
            return false;
        }

        Span<byte> block = stackalloc byte[16];
        if (Convert.FromHexString(name, block, out _, out var written) != System.Buffers.OperationStatus.Done || written != 16)
        {
            return false;
        }

        Span<byte> plain = stackalloc byte[16];
        lock (_names)
        {
            _names.DecryptEcb(block, plain, PaddingMode.None);
        }

        id = new Guid(plain, bigEndian: true);
        return true;
    }

    /// <summary>The name a file of an object is stored under: an HMAC of the object and its name, 32 hex digits.</summary>
    public string FileName(Guid objectId, string name)
    {
        var input = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        objectId.TryWriteBytes(input, bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, input.AsSpan(16));
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_nameKey, input, mac);
        return Convert.ToHexStringLower(mac[..16]);
    }

    // ---- The descriptor ----

    /// <summary>The MAC over what <c>repo.json</c> says about the repository and its key (for <see cref="RepositoryEncryption.Check"/>).</summary>
    public string DescriptorCheck(RepositoryDescriptor descriptor)
    {
        var e = descriptor.Encryption ?? throw new ArgumentException("The repository is not encrypted.", nameof(descriptor));
        var text = string.Join(
            '|',
            "bdfu-repo-check-v1",
            descriptor.RepositoryId.ToString("N"),
            descriptor.FormatVersion,
            descriptor.ChunkSize,
            descriptor.Hash,
            string.Join(',', descriptor.Features ?? []),
            e.Algorithm,
            e.Fingerprint,
            e.Kdf,
            e.MemoryKiB,
            e.Iterations,
            e.Parallelism,
            e.Salt);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_checkKey, Encoding.UTF8.GetBytes(text), mac);
        return Convert.ToBase64String(mac[..16]);
    }

    public void Dispose()
    {
        _names.Dispose();
        foreach (var key in new[] { _idKey, _dataKey, _fileKey, _nameKey, _checkKey })
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private AesGcm RecordAes(ChunkId storageId)
    {
        Span<byte> info = stackalloc byte[ChunkId.Size];
        storageId.WriteTo(info);
        Span<byte> key = stackalloc byte[32];
        HKDF.Expand(HashAlgorithmName.SHA256, _dataKey, key, info);
        var aes = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
        return aes;
    }

    private AesGcm FileAes(ReadOnlySpan<byte> salt)
    {
        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _fileKey, key, salt, "bdfu-file-v1"u8);
        var aes = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
        return aes;
    }

    private static byte[] FileAssociatedData(ReadOnlySpan<byte> header, string context)
    {
        var result = new byte[header.Length + Encoding.UTF8.GetByteCount(context)];
        header.CopyTo(result);
        Encoding.UTF8.GetBytes(context, result.AsSpan(header.Length));
        return result;
    }
}
