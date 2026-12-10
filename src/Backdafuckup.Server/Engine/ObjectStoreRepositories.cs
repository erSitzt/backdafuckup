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
            settings.PinnedSpkiSha256, accessKey.Trim(), secretKey, proxyId, $"proxy {proxyName}", takeOver, settings.MinRepackAgeDays, settings.QuotaBytes, settings.RepackUnusedPercent,
            settings.ObjectLockMode, settings.ImmutableDays);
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
    /// Creates a repository in the empty prefix (encrypted with <paramref name="encryption"/>, with the Object Lock of
    /// <paramref name="settings"/>), or opens the one there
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
            new S3ObjectStore(s3), CacheDirectory(repositoryId), Options(settings, takeOver), cancellationToken, chunkSize, compressionLevel, time, packTargetSize, encryption,
            settings.LockSettings()).ConfigureAwait(false);
        return (created, false);
    }

    /// <summary>
    /// Looks at a bucket's prefix before a repository is added there: the endpoint's certificate (to pin it), whether
    /// the keys work, whether the prefix is empty, holds a repository (and who holds that now) or other objects, and
    /// whether the bucket can keep restore points with S3 Object Lock (versioning, Object Lock, no default retention,
    /// a clock close to this server's).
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

            var (lockState, skew, lockProblem) = await LockStateAsync(store, cancellationToken).ConfigureAwait(false);
            ObjectStoreProbeDto WithLock(ObjectStoreProbeDto probe) => probe with
            {
                ObjectLockEnabled = lockState?.ObjectLockEnabled,
                VersioningEnabled = lockState?.VersioningEnabled,
                DefaultRetention = lockState?.DefaultRetention is { } retention
                    ? $"{retention.Mode.ToString().ToLowerInvariant()}, {(retention.Days is { } days ? $"{days} day(s)" : $"{retention.Years} year(s)")}"
                    : null,
                ClockSkewSeconds = skew is { } s ? (int)Math.Round(s.TotalSeconds) : null,
                ObjectLockProblem = lockProblem,
            };

            // A repository whose repo.json was deleted or overwritten while its earlier version is kept (an attack on one
            // with S3 Object Lock): it comes back with a rollback, not by adding or creating anything here.
            if (lockState?.VersioningEnabled == true && !await DescriptorReadableAsync(store, cancellationToken).ConfigureAwait(false)
                && await ObjectStoreRepository.FindHiddenAsync(store, cancellationToken).ConfigureAwait(false) is { } hidden)
            {
                return WithLock(new ObjectStoreProbeDto(
                    "Attacked",
                    $"{s3.Location} holds a repository (created {hidden.Descriptor.CreatedUtc:yyyy-MM-dd}) whose repo.json was {(hidden.Deleted ? "deleted" : "overwritten")} " +
                    $"at {hidden.ChangedUtc:yyyy-MM-dd HH:mm:ss} UTC, while its earlier version is kept: it looks attacked, since then at the latest. Roll it back to a " +
                    "time before the attack (Repositories, the repository's menu, Roll back) before it is used or added again.",
                    certificate, hidden.Descriptor.RepositoryId, hidden.Descriptor.ChunkSize / 1024)
                {
                    EncryptionFingerprint = hidden.Descriptor.Encryption?.Fingerprint,
                    RepositoryObjectLock = hidden.Descriptor.ObjectLock?.ToString(),
                });
            }

            if (first is null)
            {
                // The keys may write and delete there (on a bucket with versions, the probe's version goes for good).
                var key = $".bdfu-probe-{Guid.NewGuid():N}";
                if (lockState?.VersioningEnabled == true)
                {
                    var version = await store.PutVersionAsync(key, "backdafuckup"u8.ToArray(), ifAbsent: false, retention: null, cancellationToken).ConfigureAwait(false);
                    await store.DeleteVersionAsync(key, version, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await store.PutAsync(key, "backdafuckup"u8.ToArray(), ifAbsent: false, cancellationToken).ConfigureAwait(false);
                    await store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                }

                // Versions of deleted objects keep a repository with Object Lock out (they would mix with its own in a rollback).
                string? oldVersion = null;
                if (lockState?.VersioningEnabled == true)
                {
                    await foreach (var version in store.ListVersionsAsync(string.Empty, cancellationToken).ConfigureAwait(false))
                    {
                        oldVersion = version.Key;
                        break;
                    }
                }

                return WithLock(new ObjectStoreProbeDto("Empty", $"{s3.Location} is empty and writable: a new repository is created there.", certificate)) with
                {
                    ObjectLockProblem = lockProblem ?? (oldVersion is null ? null : $"{s3.Location} still holds versions of deleted objects (e.g. '{oldVersion}'); a repository with Object Lock needs a prefix without any."),
                };
            }

            if (await store.TryGetAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false) is { } json)
            {
                RepositoryDescriptor? descriptor;
                try
                {
                    descriptor = JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor);
                }
                catch (JsonException ex)
                {
                    return WithLock(new ObjectStoreProbeDto("NotEmpty", $"{s3.Location} holds a repo.json that cannot be read ({ex.Message}).", certificate));
                }

                var heldBy = await HeldByAsync(store, cancellationToken).ConfigureAwait(false);
                return WithLock(new ObjectStoreProbeDto(
                    "Repository",
                    $"{s3.Location} holds a repository (created {descriptor?.CreatedUtc:yyyy-MM-dd}): it is added and its restore points are imported." +
                    (descriptor?.Encryption is { } encryption ? $" It is encrypted with the key {encryption.Fingerprint}, which must be in the key list (Settings → Keys)." : string.Empty) +
                    (descriptor?.ObjectLock is { } objectLock ? $" Its restore points are kept with S3 Object Lock ({objectLock})." : string.Empty) +
                    (heldBy is null ? string.Empty : $" It is in use by {heldBy} now; adding it here takes it over from there."),
                    certificate, descriptor?.RepositoryId, descriptor?.ChunkSize / 1024, heldBy)
                {
                    EncryptionFingerprint = descriptor?.Encryption?.Fingerprint,
                    RepositoryObjectLock = descriptor?.ObjectLock?.ToString(),
                });
            }

            return WithLock(new ObjectStoreProbeDto("NotEmpty", $"{s3.Location} holds other objects (e.g. '{first.Key}'); a repository needs a prefix of its own.", certificate));
        }
        catch (IOException ex)
        {
            return new ObjectStoreProbeDto("Denied", ex.Message, certificate);
        }
    }

    private static async Task<bool> DescriptorReadableAsync(S3ObjectStore store, CancellationToken cancellationToken)
    {
        if (await store.TryGetAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false) is not { } json)
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor) is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The bucket's versioning and Object Lock, how far this server's clock is off the service's, and why a repository
    /// with Object Lock cannot be made there (null: it can). A service that does not answer about Object Lock has none.
    /// </summary>
    private async Task<(BucketLockState? State, TimeSpan? Skew, string? Problem)> LockStateAsync(S3ObjectStore store, CancellationToken cancellationToken)
    {
        BucketLockState? state;
        try
        {
            state = await store.GetLockStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return (null, null, $"The service does not say whether the bucket has S3 Object Lock: {ex.Message}");
        }

        TimeSpan? skew = null;
        try
        {
            skew = await store.ServerTimeAsync(cancellationToken).ConfigureAwait(false) is { } serverTime ? time.GetUtcNow() - serverTime : null;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // Not known: not held against it.
        }

        var problem = !state.ObjectLockEnabled ? "The bucket has no S3 Object Lock; it can only be turned on when a bucket is made (make a new bucket with Object Lock at the provider)."
            : !state.VersioningEnabled ? "The bucket has versioning suspended; S3 Object Lock needs it enabled."
            : state.DefaultRetention is not null ? "The bucket locks every new object by default; remove the default retention at the provider (the repository locks what it writes itself, and its lease and indexes must stay deletable)."
            : skew is { } off && off.Duration() > ObjectStoreRepository.ObjectLockClockMargin ? $"This server's clock is {off.Duration().TotalMinutes:0} minutes off the service's; set its time (NTP) first."
            : null;
        return (state, skew, problem);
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
