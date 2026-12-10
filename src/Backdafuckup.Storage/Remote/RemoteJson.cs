using System.Text.Json;
using System.Text.Json.Serialization;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>JSON of the repository protocol, and the exceptions an error frame carries across.</summary>
public static class RemoteJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.Strict };
        options.Converters.Add(new ChunkIdConverter());
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>The error frame of an exception thrown on the host.</summary>
    public static RemoteError FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            RestorePointPinnedException => new RemoteError(nameof(RestorePointPinnedException), exception.Message) { Id = IdIn(exception.Message) },
            SqlBackupPinnedException pinned => new RemoteError(nameof(SqlBackupPinnedException), exception.Message) { Id = pinned.SqlBackupId },
            ImmutableObjectException immutable => new RemoteError(nameof(ImmutableObjectException), exception.Message) { Id = immutable.Id, Until = immutable.Until, What = immutable.What },
            ChunkCorruptException corrupt => new RemoteError(nameof(ChunkCorruptException), corrupt.Reason) { Chunk = ChunkIds.Hex(corrupt.ChunkId) },
            ChunkMissingException missing => new RemoteError(nameof(ChunkMissingException), exception.Message) { Chunk = ChunkIds.Hex(missing.ChunkId) },
            RepositoryKeyRequiredException required => new RemoteError(nameof(RepositoryKeyRequiredException), exception.Message)
            {
                Id = required.RepositoryId, Location = required.Location, Encryption = required.Encryption,
            },
            RepositoryTamperedException tampered => new RemoteError(nameof(RepositoryTamperedException), exception.Message)
            {
                Id = tampered.RepositoryId, Location = tampered.Location, Until = tampered.ChangedUtc, What = tampered.Deleted ? "deleted" : "overwritten",
            },
            RepositoryKeyMismatchException mismatch => new RemoteError(nameof(RepositoryKeyMismatchException), exception.Message)
            {
                Id = mismatch.RepositoryId, Location = mismatch.Location,
                Encryption = new RepositoryEncryption(string.Empty, mismatch.Fingerprint, string.Empty, 0, 0, 0, string.Empty, string.Empty),
            },
            _ => new RemoteError(exception.GetType().Name, exception.Message),
        };

        static Guid? IdIn(string message) =>
            message.Split(' ').Select(w => Guid.TryParse(w, out var id) ? id : (Guid?)null).FirstOrDefault(id => id is not null);
    }

    /// <summary>The exception to throw on the caller's side: the kinds callers handle by type, else <see cref="RemoteRepositoryException"/>.</summary>
    public static Exception ToException(RemoteError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Type switch
        {
            nameof(KeyNotFoundException) => new KeyNotFoundException(error.Message),
            nameof(RestorePointPinnedException) when error.Id is { } id => new RestorePointPinnedException(id),
            nameof(SqlBackupPinnedException) when error.Id is { } id => new SqlBackupPinnedException(id),
            nameof(ImmutableObjectException) when error is { Id: { } id, Until: { } until } => new ImmutableObjectException(error.What ?? ImmutableObjectException.RestorePoint, id, until),
            nameof(ChunkCorruptException) when error.Chunk is { } chunk => new ChunkCorruptException(ChunkIds.FromHex(chunk), error.Message),
            nameof(ChunkMissingException) when error.Chunk is { } chunk => new ChunkMissingException(ChunkIds.FromHex(chunk), detail: error.Message),
            nameof(RepositoryKeyRequiredException) when error is { Id: { } id, Encryption: { } encryption } => new RepositoryKeyRequiredException(id, error.Location ?? "?", encryption),
            nameof(RepositoryKeyMismatchException) when error is { Id: { } id, Encryption: { } encryption } => new RepositoryKeyMismatchException(id, error.Location ?? "?", encryption.Fingerprint),
            nameof(RepositoryTamperedException) when error is { Id: { } id, Until: { } changed } => new RepositoryTamperedException(error.Location ?? "?", id, changed, error.What == "deleted"),
            nameof(InvalidOperationException) => new InvalidOperationException(error.Message),
            nameof(ArgumentException) => new ArgumentException(error.Message),
            nameof(InvalidDataException) => new InvalidDataException(error.Message),
            nameof(FileNotFoundException) => new FileNotFoundException(error.Message),
            nameof(DirectoryNotFoundException) => new DirectoryNotFoundException(error.Message),
            nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(error.Message),
            nameof(OperationCanceledException) or nameof(TaskCanceledException) => new OperationCanceledException(error.Message),
            nameof(DirectSourceUnavailableException) => new DirectSourceUnavailableException(error.Message),
            _ => new RemoteRepositoryException(error.Type, error.Message),
        };
    }

    private sealed class ChunkIdConverter : JsonConverter<ChunkId>
    {
        public override ChunkId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            ChunkIds.FromHex(reader.GetString() ?? throw new JsonException("A chunk id is empty."));

        public override void Write(Utf8JsonWriter writer, ChunkId value, JsonSerializerOptions options) => writer.WriteStringValue(ChunkIds.Hex(value));
    }
}

/// <summary>Chunk ids in frames: lists as 32 bytes each in the data part, single ids as hex.</summary>
public static class ChunkIds
{
    public static string Hex(ChunkId id)
    {
        Span<byte> bytes = stackalloc byte[ChunkId.Size];
        id.WriteTo(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public static ChunkId FromHex(string hex) => ChunkId.FromBytes(Convert.FromHexString(hex));

    public static byte[] Pack(ReadOnlySpan<ChunkId> ids)
    {
        var bytes = new byte[ids.Length * ChunkId.Size];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i].WriteTo(bytes.AsSpan(i * ChunkId.Size, ChunkId.Size));
        }

        return bytes;
    }

    public static ChunkId[] Unpack(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % ChunkId.Size != 0)
        {
            throw new InvalidDataException($"A list of chunk ids has {bytes.Length} bytes, not a multiple of {ChunkId.Size}.");
        }

        var ids = new ChunkId[bytes.Length / ChunkId.Size];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = ChunkId.FromBytes(bytes.Slice(i * ChunkId.Size, ChunkId.Size));
        }

        return ids;
    }
}
