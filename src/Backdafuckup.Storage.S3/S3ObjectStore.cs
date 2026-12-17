using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Tls;
using S3LockMode = Amazon.S3.ObjectLockMode;

namespace Backdafuckup.Storage.S3;

/// <summary>
/// An S3 bucket and prefix as an <see cref="IObjectStore"/> (spec 2026-11-27-0924), on the AWS SDK for .NET. Uploads
/// carry Content-MD5; files larger than <see cref="MultipartThreshold"/> go in parts; a put that must not overwrite asks
/// first and sends If-None-Match. Errors name the location and the key; a certificate the endpoint is not trusted with
/// is named by its key, to pin it. With versioning and Object Lock on the bucket (spec 2026-12-09-2316), puts lock the
/// version they make and versions are listed, deleted, read and copied back by id.
/// </summary>
public sealed class S3ObjectStore : IVersionedObjectStore
{
    private readonly S3Settings _settings;
    private readonly AmazonS3Client _client;
    private readonly string _root;

    public S3ObjectStore(S3Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings.Validated();
        _root = _settings.Prefix.Length == 0 ? string.Empty : _settings.Prefix + "/";
        var config = new AmazonS3Config
        {
            ServiceURL = _settings.Endpoint.ToString(),
            AuthenticationRegion = _settings.Region,
            ForcePathStyle = _settings.PathStyle,
            Timeout = _settings.RequestTimeout,
            MaxErrorRetry = 4,
            RetryMode = RequestRetryMode.Standard,
            HttpClientFactory = new TrustingHttpClientFactory(_settings),
        };
        if (_settings.ChecksumsWhenRequired)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }

        _client = new AmazonS3Client(new BasicAWSCredentials(_settings.AccessKey, _settings.SecretKey), config);
    }

    /// <summary>The client of a repository on object storage a proxy holds (its arguments from the server).</summary>
    public static IObjectStore FromArgs(Remote.ObjectStoreArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return new S3ObjectStore(new S3Settings
        {
            Endpoint = Uri.TryCreate(args.Endpoint, UriKind.Absolute, out var endpoint) ? endpoint : throw new ArgumentException($"'{args.Endpoint}' is not a URL.", nameof(args)),
            Region = args.Region,
            Bucket = args.Bucket,
            Prefix = args.Prefix,
            PathStyle = args.PathStyle,
            ChecksumsWhenRequired = args.ChecksumsWhenRequired,
            TrustMode = Enum.Parse<TlsTrustMode>(args.TrustMode, ignoreCase: true),
            PinnedSpkiSha256 = args.PinnedSpkiSha256,
            AccessKey = args.AccessKey,
            SecretKey = args.SecretKey,
        });
    }

    /// <summary>Files above this go in parts.</summary>
    public long MultipartThreshold { get; init; } = 256L << 20;

    /// <summary>The size of a part (at least 5 MiB, the S3 minimum).</summary>
    public long PartSize { get; init; } = 64L << 20;

    /// <summary>Keys per listing request (1000 at most).</summary>
    public int ListPageSize { get; init; } = 1000;

    public string Location => _settings.Location;

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, CancellationToken cancellationToken) =>
        PutVersionAsync(key, content, ifAbsent, null, cancellationToken);

    public Task PutFileAsync(string key, string path, CancellationToken cancellationToken) => PutFileVersionAsync(key, path, null, cancellationToken);

    public async Task<string> PutVersionAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        if (ifAbsent && await HeadAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new ObjectExistsException(Location, key);
        }

        return await CallAsync("put", key, async () =>
        {
            using var stream = new MemoryStream(content.ToArray(), writable: false);
            var request = new PutObjectRequest
            {
                BucketName = _settings.Bucket,
                Key = _root + key,
                InputStream = stream,
                AutoCloseStream = false,
                MD5Digest = Convert.ToBase64String(MD5.HashData(content.Span)),
                UseChunkEncoding = false,
            };
            if (ifAbsent)
            {
                request.IfNoneMatch = "*";
            }

            if (retention is { } locked)
            {
                (request.ObjectLockMode, request.ObjectLockRetainUntilDate) = (Mode(locked.Mode), locked.Until.UtcDateTime);
            }

            try
            {
                return VersionOf((await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false)).VersionId);
            }
            catch (AmazonS3Exception ex) when (ifAbsent && ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                throw new ObjectExistsException(Location, key);
            }
        }).ConfigureAwait(false);
    }

    public async Task<string> PutFileVersionAsync(string key, string path, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        if (length > MultipartThreshold)
        {
            return await PutInPartsAsync(key, path, length, retention, cancellationToken).ConfigureAwait(false);
        }

        return await CallAsync("put", key, async () =>
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var md5 = Convert.ToBase64String(await MD5.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
            file.Position = 0;
            var request = new PutObjectRequest { BucketName = _settings.Bucket, Key = _root + key, InputStream = file, AutoCloseStream = false, MD5Digest = md5, UseChunkEncoding = false };
            if (retention is { } locked)
            {
                (request.ObjectLockMode, request.ObjectLockRetainUntilDate) = (Mode(locked.Mode), locked.Until.UtcDateTime);
            }

            return VersionOf((await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false)).VersionId);
        }).ConfigureAwait(false);
    }

    public Task<ObjectVersionInfo?> HeadVersionAsync(string key, string? versionId, CancellationToken cancellationToken) =>
        CallAsync<ObjectVersionInfo?>("head", key, async () =>
        {
            try
            {
                var response = await _client.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = _settings.Bucket, Key = _root + key, VersionId = versionId }, cancellationToken).ConfigureAwait(false);
                var retention = response.ObjectLockMode is { } mode && response.ObjectLockRetainUntilDate is { } until
                    ? new ObjectRetention(Mode(mode.Value), Utc(until))
                    : null;
                return new ObjectVersionInfo(key, VersionOf(response.VersionId), response.ContentLength, Utc(response.LastModified), retention);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                // None, or a delete marker.
                return null;
            }
        });

    public Task<byte[]?> TryGetVersionAsync(string key, string versionId, CancellationToken cancellationToken) =>
        CallAsync<byte[]?>("get", key, async () =>
        {
            try
            {
                using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _settings.Bucket, Key = _root + key, VersionId = versionId }, cancellationToken)
                    .ConfigureAwait(false);
                using var memory = new MemoryStream();
                await response.ResponseStream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                return memory.ToArray();
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return null;
            }
        });

    public Task ExtendRetentionAsync(string key, string versionId, ObjectRetention retention, CancellationToken cancellationToken) =>
        CallAsync("lock", key, async () =>
        {
            try
            {
                await _client.PutObjectRetentionAsync(new PutObjectRetentionRequest
                {
                    BucketName = _settings.Bucket,
                    Key = _root + key,
                    VersionId = versionId,
                    Retention = new ObjectLockRetention { Mode = RetentionMode(retention.Mode), RetainUntilDate = retention.Until.UtcDateTime },
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (IsLocked(ex))
            {
                throw new ObjectLockedException(Location, key, $"its retention cannot become {retention.Mode} until {retention.Until:yyyy-MM-dd HH:mm:ss} UTC ({ex.ErrorCode}: {ex.Message})");
            }
        });

    public async IAsyncEnumerable<ObjectVersion> ListVersionsAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? keyMarker = null, versionMarker = null;
        do
        {
            var page = await CallAsync("list versions", prefix, () => _client.ListVersionsAsync(
                new ListVersionsRequest { BucketName = _settings.Bucket, Prefix = _root + prefix, KeyMarker = keyMarker, VersionIdMarker = versionMarker, MaxKeys = ListPageSize },
                cancellationToken)).ConfigureAwait(false);
            foreach (var item in page.Versions ?? [])
            {
                if (item.Key.StartsWith(_root, StringComparison.Ordinal))
                {
                    yield return new ObjectVersion(
                        item.Key[_root.Length..], VersionOf(item.VersionId), item.Size ?? 0, Utc(item.LastModified), item.IsLatest == true, item.IsDeleteMarker == true);
                }
            }

            (keyMarker, versionMarker) = page.IsTruncated == true ? (page.NextKeyMarker, page.NextVersionIdMarker) : (null, null);
        }
        while (keyMarker is not null);
    }

    public Task DeleteVersionAsync(string key, string versionId, CancellationToken cancellationToken) =>
        CallAsync("delete version", key, async () =>
        {
            try
            {
                await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _settings.Bucket, Key = _root + key, VersionId = versionId }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Gone already.
            }
            catch (AmazonS3Exception ex) when (IsLocked(ex))
            {
                throw new ObjectLockedException(Location, key, $"version {versionId} cannot be deleted ({ex.ErrorCode}: {ex.Message})");
            }
        });

    public Task<string> CopyVersionAsync(string key, string versionId, ObjectRetention? retention, CancellationToken cancellationToken) =>
        CallAsync("copy version", key, async () =>
        {
            var request = new CopyObjectRequest
            {
                SourceBucket = _settings.Bucket,
                SourceKey = _root + key,
                SourceVersionId = versionId,
                DestinationBucket = _settings.Bucket,
                DestinationKey = _root + key,
            };
            if (retention is { } locked)
            {
                (request.ObjectLockMode, request.ObjectLockRetainUntilDate) = (Mode(locked.Mode), locked.Until.UtcDateTime);
            }

            return VersionOf((await _client.CopyObjectAsync(request, cancellationToken).ConfigureAwait(false)).VersionId);
        });

    public Task<BucketLockState> GetLockStateAsync(CancellationToken cancellationToken) =>
        CallAsync("read the lock configuration", string.Empty, async () =>
        {
            var versioning = await _client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = _settings.Bucket }, cancellationToken).ConfigureAwait(false);
            var enabled = versioning.VersioningConfig?.Status == VersionStatus.Enabled;
            try
            {
                var configuration = (await _client.GetObjectLockConfigurationAsync(
                    new GetObjectLockConfigurationRequest { BucketName = _settings.Bucket }, cancellationToken).ConfigureAwait(false)).ObjectLockConfiguration;
                var defaults = configuration?.Rule?.DefaultRetention is { Mode: { } mode } retention
                    ? new BucketDefaultRetention(Mode(mode.Value), retention.Days, retention.Years)
                    : null;
                return new BucketLockState(enabled, configuration?.ObjectLockEnabled == ObjectLockEnabled.Enabled, defaults);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
            {
                // No lock configuration (ObjectLockConfigurationNotFoundError), or a service without Object Lock.
                return new BucketLockState(enabled, false, null);
            }
        });

    public async Task<DateTimeOffset?> ServerTimeAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(_settings.TrustMode, _settings.PinnedSpkiSha256) },
        })
        {
            Timeout = _settings.RequestTimeout,
        };
        try
        {
            using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, _settings.Endpoint), cancellationToken).ConfigureAwait(false);
            return response.Headers.Date;
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"{Location}: asking for the time failed: {await DescribeAsync(ex).ConfigureAwait(false)}", ex);
        }
    }

    public Task<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken) =>
        CallAsync<byte[]?>("get", key, async () =>
        {
            try
            {
                using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _settings.Bucket, Key = _root + key }, cancellationToken).ConfigureAwait(false);
                using var memory = new MemoryStream();
                await response.ResponseStream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                return memory.ToArray();
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task GetFileAsync(string key, string path, CancellationToken cancellationToken) =>
        CallAsync("get", key, async () =>
        {
            using var response = await GetAsync(key, null, cancellationToken).ConfigureAwait(false);
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
            await response.ResponseStream.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        });

    public Task ReadRangeAsync(string key, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
        {
            return Task.CompletedTask;
        }

        return CallAsync("read", key, async () =>
        {
            using var response = await GetAsync(key, new ByteRange(offset, offset + destination.Length - 1), cancellationToken).ConfigureAwait(false);
            var read = await response.ResponseStream.ReadAtLeastAsync(destination, destination.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read < destination.Length)
            {
                throw new InvalidDataException($"Object '{key}' in {Location} ends at {offset + read}, before {offset + destination.Length}.");
            }
        });
    }

    public Task<ObjectInfo?> HeadAsync(string key, CancellationToken cancellationToken) =>
        CallAsync<ObjectInfo?>("head", key, async () =>
        {
            try
            {
                var response = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _settings.Bucket, Key = _root + key }, cancellationToken)
                    .ConfigureAwait(false);
                return new ObjectInfo(key, response.ContentLength, Utc(response.LastModified));
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
        CallAsync("delete", key, async () =>
        {
            try
            {
                await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _settings.Bucket, Key = _root + key }, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Gone already.
            }
        });

    public async IAsyncEnumerable<ObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? token = null;
        do
        {
            var page = await CallAsync("list", prefix, () => _client.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = _settings.Bucket, Prefix = _root + prefix, ContinuationToken = token, MaxKeys = ListPageSize },
                cancellationToken)).ConfigureAwait(false);
            foreach (var item in page.S3Objects ?? [])
            {
                if (item.Key.StartsWith(_root, StringComparison.Ordinal))
                {
                    yield return new ObjectInfo(item.Key[_root.Length..], item.Size ?? 0, Utc(item.LastModified));
                }
            }

            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (token is not null);
    }

    public async Task<int> AbortStaleUploadsAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        var aborted = 0;
        string? keyMarker = null, uploadMarker = null;
        do
        {
            ListMultipartUploadsResponse page;
            try
            {
                page = await CallAsync("list uploads", string.Empty, () => _client.ListMultipartUploadsAsync(
                    new ListMultipartUploadsRequest { BucketName = _settings.Bucket, Prefix = _root, KeyMarker = keyMarker, UploadIdMarker = uploadMarker },
                    cancellationToken)).ConfigureAwait(false);
            }
            catch (IOException ex) when (ex.InnerException is AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.Forbidden })
            {
                // Some services (or the key's policy) allow uploads but not listing them.
                throw new UnauthorizedAccessException(ex.Message, ex);
            }

            foreach (var upload in page.MultipartUploads ?? [])
            {
                if (upload.Initiated is { } initiated && Utc(initiated) < startedBefore)
                {
                    await CallAsync("abort upload", upload.Key, () => _client.AbortMultipartUploadAsync(
                        new AbortMultipartUploadRequest { BucketName = _settings.Bucket, Key = upload.Key, UploadId = upload.UploadId }, cancellationToken)).ConfigureAwait(false);
                    aborted++;
                }
            }

            (keyMarker, uploadMarker) = page.IsTruncated == true ? (page.NextKeyMarker, page.NextUploadIdMarker) : (null, null);
        }
        while (keyMarker is not null);

        return aborted;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private static DateTimeOffset Utc(DateTime? time) =>
        time is { } t ? new DateTimeOffset(t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime()) : DateTimeOffset.MinValue;

    private async Task<GetObjectResponse> GetAsync(string key, ByteRange? range, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetObjectAsync(new GetObjectRequest { BucketName = _settings.Bucket, Key = _root + key, ByteRange = range }, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ObjectNotFoundException(Location, key);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new InvalidDataException($"Object '{key}' in {Location} is shorter than {range?.End + 1} bytes.");
        }
    }

    /// <summary>
    /// A refusal because of a lock: AWS answers 403 AccessDenied; services of the S3 API family answer 400 InvalidRequest
    /// "Object is WORM protected and cannot be overwritten".
    /// </summary>
    private static bool IsLocked(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.Forbidden
        || (ex.StatusCode == HttpStatusCode.BadRequest && ex.Message is { } message
            && (message.Contains("WORM", StringComparison.OrdinalIgnoreCase) || message.Contains("retention", StringComparison.OrdinalIgnoreCase)
                || message.Contains("locked", StringComparison.OrdinalIgnoreCase)));

    private static string VersionOf(string? versionId) => string.IsNullOrEmpty(versionId) ? "null" : versionId;

    private static S3LockMode Mode(ObjectLockMode mode) => mode == ObjectLockMode.Compliance ? S3LockMode.Compliance : S3LockMode.Governance;

    private static ObjectLockMode Mode(string mode) =>
        string.Equals(mode, "COMPLIANCE", StringComparison.OrdinalIgnoreCase) ? ObjectLockMode.Compliance : ObjectLockMode.Governance;

    private static ObjectLockRetentionMode RetentionMode(ObjectLockMode mode) =>
        mode == ObjectLockMode.Compliance ? ObjectLockRetentionMode.Compliance : ObjectLockRetentionMode.Governance;

    private async Task<string> PutInPartsAsync(string key, string path, long length, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        var initiate = new InitiateMultipartUploadRequest { BucketName = _settings.Bucket, Key = _root + key };
        if (retention is { } locked)
        {
            (initiate.ObjectLockMode, initiate.ObjectLockRetainUntilDate) = (Mode(locked.Mode), locked.Until.UtcDateTime);
        }

        var started = await CallAsync("start upload", key, () => _client.InitiateMultipartUploadAsync(initiate, cancellationToken)).ConfigureAwait(false);
        try
        {
            var parts = new List<PartETag>();
            var buffer = new byte[PartSize];
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            for (var (number, offset) = (1, 0L); offset < length; number++, offset += PartSize)
            {
                var size = (int)Math.Min(PartSize, length - offset);
                await file.ReadExactlyAsync(buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                var partNumber = number;
                var uploaded = await CallAsync("put part", key, async () =>
                {
                    using var stream = new MemoryStream(buffer, 0, size, writable: false);
                    return await _client.UploadPartAsync(new UploadPartRequest
                    {
                        BucketName = _settings.Bucket,
                        Key = _root + key,
                        UploadId = started.UploadId,
                        PartNumber = partNumber,
                        InputStream = stream,
                        PartSize = size,
                        MD5Digest = Convert.ToBase64String(MD5.HashData(buffer.AsSpan(0, size))),
                        UseChunkEncoding = false,
                    }, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
                parts.Add(new PartETag(partNumber, uploaded.ETag));
            }

            var completed = await CallAsync("complete upload", key, () => _client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest { BucketName = _settings.Bucket, Key = _root + key, UploadId = started.UploadId, PartETags = parts }, cancellationToken))
                .ConfigureAwait(false);
            return VersionOf(completed.VersionId);
        }
        catch
        {
            try
            {
                await _client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest { BucketName = _settings.Bucket, Key = _root + key, UploadId = started.UploadId }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception abortFailed) when (abortFailed is AmazonServiceException or HttpRequestException or IOException)
            {
                // Garbage collection aborts it after a day.
            }

            throw;
        }
    }

    private async Task CallAsync(string operation, string key, Func<Task> call) =>
        await CallAsync<object?>(operation, key, async () =>
        {
            await call().ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);

    /// <summary>Runs a request; failures become <see cref="IOException"/>s that name the location, the key and the cause.</summary>
    private async Task<T> CallAsync<T>(string operation, string key, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            throw;
        }
        catch (AmazonS3Exception ex)
        {
            throw new IOException($"{Location}: {operation} of '{key}' failed: {(int)ex.StatusCode} {ex.ErrorCode}: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            throw new IOException($"{Location}: {operation} of '{key}' failed: {await DescribeAsync(ex).ConfigureAwait(false)}", ex);
        }
    }

    /// <summary>The cause of a failed connection; for an untrusted certificate the key to pin.</summary>
    private async Task<string> DescribeAsync(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null && inner is not AuthenticationException)
        {
            inner = inner.InnerException;
        }

        if (inner is AuthenticationException)
        {
            try
            {
                var (certificate, systemValid) = await CertificatePinning.ProbeAsync(_settings.Endpoint.Host, _settings.Endpoint.Port, CancellationToken.None).ConfigureAwait(false);
                using (certificate)
                {
                    return $"the endpoint's certificate ({certificate.Subject}) is not trusted{(systemValid ? string.Empty : " by the system's certificate authorities")}; " +
                           $"to trust it, pin its key SHA-256 {CertificatePinning.SpkiSha256(certificate)}";
                }
            }
            catch (Exception probe) when (probe is IOException or System.Net.Sockets.SocketException or AuthenticationException or OperationCanceledException)
            {
                return $"TLS failed: {inner.Message}";
            }
        }

        return inner.Message;
    }

    /// <summary>HTTP clients that check the endpoint's certificate as the settings say (the system's authorities, or the pinned keys).</summary>
    private sealed class TrustingHttpClientFactory(S3Settings settings) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32,
            SslOptions =
            {
                RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(settings.TrustMode, settings.PinnedSpkiSha256),
            },
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        public override string GetConfigUniqueString(IClientConfig clientConfig) =>
            $"backdafuckup-s3:{settings.Endpoint}:{settings.TrustMode}:{string.Join(',', settings.PinnedSpkiSha256)}";
    }
}
