using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Core.Tls;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Storage;
using Backdafuckup.Storage.S3;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Repositories on S3-compatible object storage, as this server holds them (spec 2026-11-27-0924): their settings and
/// keys made into an S3 client, their local cache in the data directory, this installation as the holder of their
/// leases, and the look at a bucket before one is added.
/// </summary>
public sealed class ObjectStoreRepositories(ServerPaths paths, CredentialProtector protector, TimeProvider time)
{
    private readonly Lazy<Guid> _installation = new(() => ReadOrCreateInstallationId(paths.InstallationIdPath));

    /// <summary>This installation, as leases name it (kept across restarts, so that a restart takes its repositories back at once).</summary>
    public Guid InstallationId => _installation.Value;

    public static string OwnerName => $"backup server {Environment.MachineName}";

    /// <summary>The local cache of a repository (index, manifests and indexes of disks, packs being written).</summary>
    public string CacheDirectory(Guid repositoryId) => Path.Combine(paths.ObjectStoreCacheDirectory, repositoryId.ToString("N"));

    public static S3Settings Settings(ObjectStoreSettings settings, string accessKey, string secretKey)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new S3Settings
        {
            Endpoint = Uri.TryCreate(settings.Endpoint.Trim(), UriKind.Absolute, out var endpoint) ? endpoint : throw new ArgumentException($"'{settings.Endpoint}' is not a URL.", nameof(settings)),
            Region = settings.Region,
            Bucket = settings.Bucket.Trim(),
            Prefix = settings.Prefix,
            PathStyle = settings.PathStyle,
            ChecksumsWhenRequired = settings.ChecksumsWhenRequired,
            TrustMode = settings.TrustMode,
            PinnedSpkiSha256 = settings.PinnedSpkiSha256,
            AccessKey = accessKey.Trim(),
            SecretKey = secretKey,
        }.Validated();
    }

    /// <summary>What a proxy that holds the repository needs to open it (keys included; they go over its repository connection only).</summary>
    public static Storage.Remote.ObjectStoreArgs Args(ObjectStoreSettings settings, string accessKey, string secretKey, Guid proxyId, string proxyName, bool takeOver = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new Storage.Remote.ObjectStoreArgs(
            settings.Endpoint, settings.Region, settings.Bucket, settings.Prefix, settings.PathStyle, settings.ChecksumsWhenRequired, settings.TrustMode.ToString(),
            settings.PinnedSpkiSha256, accessKey.Trim(), secretKey, proxyId, $"proxy {proxyName}", takeOver, settings.MinRepackAgeDays, settings.QuotaBytes, settings.RepackUnusedPercent);
    }

    public string Unprotect(Credential credential) => protector.Unprotect((credential ?? throw new ArgumentNullException(nameof(credential))).ProtectedSecret);

    public ObjectStoreOptions Options(ObjectStoreSettings settings, bool takeOver = false) => new()
    {
        OwnerId = InstallationId,
        OwnerName = OwnerName,
        TakeOver = takeOver,
        MinRepackAge = TimeSpan.FromDays(settings.MinRepackAgeDays),
        QuotaBytes = settings.QuotaBytes,
    };

    /// <summary>Opens a catalogued repository on object storage (its lease taken, its cache brought up to date); <paramref name="key"/> for an encrypted one.</summary>
    public async Task<LocalDirectoryRepository> OpenAsync(
        BackupRepositoryEntity entity, Credential credential, CancellationToken cancellationToken, bool takeOver = false, Storage.Crypto.RepositoryKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(credential);
        var settings = entity.ObjectStore ?? throw new InvalidOperationException($"{entity.Name} has no object storage settings.");
        var store = new S3ObjectStore(Settings(settings, credential.Username, protector.Unprotect(credential.ProtectedSecret)));
        var repository = await ObjectStoreRepository.OpenAsync(store, CacheDirectory(entity.Id), Options(settings, takeOver), cancellationToken, time, key).ConfigureAwait(false);
        repository.RepackUnusedPercent = settings.RepackUnusedPercent;
        return repository;
    }

    /// <summary>
    /// Creates a repository in the empty prefix (encrypted with <paramref name="encryption"/>), or opens the one there
    /// (to import it): <c>Imported</c> says which. An encrypted one found there is opened with <paramref name="found"/>,
    /// which is asked for the key of the repository id and key fingerprint its repo.json names.
    /// </summary>
    public async Task<(LocalDirectoryRepository Repository, bool Imported)> CreateOrOpenAsync(
        Guid repositoryId, ObjectStoreSettings settings, string accessKey, string secretKey, int chunkSize, int compressionLevel, long packTargetSize, bool takeOver,
        CancellationToken cancellationToken, Storage.Crypto.RepositoryEncryptionSetup? encryption = null,
        Func<RepositoryDescriptor, Task<Storage.Crypto.RepositoryKey?>>? found = null)
    {
        var s3 = Settings(settings, accessKey, secretKey);
        await using (var probe = new S3ObjectStore(s3))
        {
            if (await probe.TryGetAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false) is { } json)
            {
                var descriptor = JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor)
                    ?? throw new InvalidDataException($"{LocalDirectoryRepository.DescriptorFileName} of {s3.Location} is empty.");
                using var key = descriptor.Encryption is not null && found is not null ? await found(descriptor).ConfigureAwait(false) : null;
                return (await ObjectStoreRepository.OpenAsync(new S3ObjectStore(s3), CacheDirectory(repositoryId), Options(settings, takeOver), cancellationToken, time, key)
                    .ConfigureAwait(false), true);
            }
        }

        var created = await ObjectStoreRepository.CreateAsync(
            new S3ObjectStore(s3), CacheDirectory(repositoryId), Options(settings, takeOver), cancellationToken, chunkSize, compressionLevel, time, packTargetSize, encryption)
            .ConfigureAwait(false);
        return (created, false);
    }

    /// <summary>
    /// Looks at a bucket's prefix before a repository is added there: the endpoint's certificate (to pin it), whether
    /// the keys work, and whether the prefix is empty, holds a repository (and who holds that now) or other objects.
    /// </summary>
    public async Task<ObjectStoreProbeDto> ProbeAsync(ObjectStoreSettings settings, string accessKey, string secretKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        S3Settings s3;
        try
        {
            s3 = Settings(settings, accessKey, secretKey);
        }
        catch (ArgumentException ex)
        {
            return new ObjectStoreProbeDto("Denied", ex.Message, null);
        }

        CertificateDto certificate;
        try
        {
            var (presented, systemValid) = await CertificatePinning.ProbeAsync(s3.Endpoint.Host, s3.Endpoint.Port, cancellationToken).ConfigureAwait(false);
            using (presented)
            {
                var probe = CertificatePinning.ToProbe($"{s3.Endpoint.Host}:{s3.Endpoint.Port}", presented, systemValid);
                certificate = new CertificateDto(probe.HostAddress, probe.Subject, probe.Issuer, probe.NotBefore, probe.NotAfter, probe.SpkiSha256, probe.Sha256Thumbprint, probe.ValidAgainstSystemCa);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new ObjectStoreProbeDto("Unreachable", $"{s3.Endpoint.GetLeftPart(UriPartial.Authority)} cannot be reached over TLS: {ex.Message}", null);
        }

        if (s3.TrustMode == TlsTrustMode.SystemCa && !certificate.ValidAgainstSystemCa)
        {
            return new ObjectStoreProbeDto(
                "Untrusted", $"The certificate of {certificate.HostAddress} ({certificate.Subject}) is not trusted by the system's certificate authorities. Pin its key to use it.", certificate);
        }

        if (s3.TrustMode == TlsTrustMode.Pinned && !s3.PinnedSpkiSha256.Contains(certificate.SpkiSha256, StringComparer.OrdinalIgnoreCase))
        {
            return new ObjectStoreProbeDto("Untrusted", $"{certificate.HostAddress} presents a certificate with another key than the pinned one ({certificate.SpkiSha256}).", certificate);
        }

        await using var store = new S3ObjectStore(s3) { ListPageSize = 10 };
        try
        {
            ObjectInfo? first = null;
            await foreach (var item in store.ListAsync(string.Empty, cancellationToken).ConfigureAwait(false))
            {
                first = item;
                break;
            }

            if (first is null)
            {
                // The keys may write and delete there.
                var key = $".bdfu-probe-{Guid.NewGuid():N}";
                await store.PutAsync(key, "backdafuckup"u8.ToArray(), ifAbsent: false, cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                return new ObjectStoreProbeDto("Empty", $"{s3.Location} is empty and writable: a new repository is created there.", certificate);
            }

            if (await store.TryGetAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false) is { } json)
            {
                var descriptor = JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor);
                var heldBy = await HeldByAsync(store, cancellationToken).ConfigureAwait(false);
                return new ObjectStoreProbeDto(
                    "Repository",
                    $"{s3.Location} holds a repository (created {descriptor?.CreatedUtc:yyyy-MM-dd}): it is added and its restore points are imported." +
                    (descriptor?.Encryption is { } encryption ? $" It is encrypted with the key {encryption.Fingerprint}, which must be in the key list (Settings → Keys)." : string.Empty) +
                    (heldBy is null ? string.Empty : $" It is in use by {heldBy} now; adding it here takes it over from there."),
                    certificate, descriptor?.RepositoryId, descriptor?.ChunkSize / 1024, heldBy)
                {
                    EncryptionFingerprint = descriptor?.Encryption?.Fingerprint,
                };
            }

            return new ObjectStoreProbeDto("NotEmpty", $"{s3.Location} holds other objects (e.g. '{first.Key}'); a repository needs a prefix of its own.", certificate);
        }
        catch (IOException ex)
        {
            return new ObjectStoreProbeDto("Denied", ex.Message, certificate);
        }
    }

    /// <summary>Another installation that holds the repository now (its lease is fresh), or null.</summary>
    private async Task<string?> HeldByAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        if (await store.TryGetAsync("owner.json", cancellationToken).ConfigureAwait(false) is not { } json)
        {
            return null;
        }

        try
        {
            using var lease = JsonDocument.Parse(json);
            var owner = lease.RootElement.GetProperty("OwnerId").GetGuid();
            var heartbeat = lease.RootElement.GetProperty("HeartbeatUtc").GetDateTimeOffset();
            return owner != InstallationId && time.GetUtcNow() - heartbeat < TimeSpan.FromMinutes(10) ? lease.RootElement.GetProperty("OwnerName").GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static Guid ReadOrCreateInstallationId(string path)
    {
        if (File.Exists(path) && Guid.TryParse(File.ReadAllText(path).Trim(), out var id))
        {
            return id;
        }

        id = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, id.ToString("D"));
        return id;
    }
}
