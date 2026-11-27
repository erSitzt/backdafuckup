using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Tls;

namespace Backdafuckup.Storage.S3;

/// <summary>
/// An S3 bucket and prefix as an <see cref="IObjectStore"/> (spec 2026-11-27-0924), on the AWS SDK for .NET. Uploads
/// carry Content-MD5; files larger than <see cref="MultipartThreshold"/> go in parts; a put that must not overwrite asks
/// first and sends If-None-Match. Errors name the location and the key; a certificate the endpoint is not trusted with
/// is named by its key, to pin it.
/// </summary>
public sealed class S3ObjectStore : IObjectStore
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

    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, CancellationToken cancellationToken)
    {
        if (ifAbsent && await HeadAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new ObjectExistsException(Location, key);
        }

        await CallAsync("put", key, async () =>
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

            try
            {
                await _client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ifAbsent && ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                throw new ObjectExistsException(Location, key);
            }
        }).ConfigureAwait(false);
    }

    public async Task PutFileAsync(string key, string path, CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        if (length > MultipartThreshold)
        {
            await PutInPartsAsync(key, path, length, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CallAsync("put", key, async () =>
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var md5 = Convert.ToBase64String(await MD5.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
            file.Position = 0;
            await _client.PutObjectAsync(
                new PutObjectRequest { BucketName = _settings.Bucket, Key = _root + key, InputStream = file, AutoCloseStream = false, MD5Digest = md5, UseChunkEncoding = false },
                cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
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
            var page = await CallAsync("list uploads", string.Empty, () => _client.ListMultipartUploadsAsync(
                new ListMultipartUploadsRequest { BucketName = _settings.Bucket, Prefix = _root, KeyMarker = keyMarker, UploadIdMarker = uploadMarker },
                cancellationToken)).ConfigureAwait(false);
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

    private async Task PutInPartsAsync(string key, string path, long length, CancellationToken cancellationToken)
    {
        var started = await CallAsync("start upload", key, () => _client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = _settings.Bucket, Key = _root + key }, cancellationToken)).ConfigureAwait(false);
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

            await CallAsync("complete upload", key, () => _client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest { BucketName = _settings.Bucket, Key = _root + key, UploadId = started.UploadId, PartETags = parts }, cancellationToken))
                .ConfigureAwait(false);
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
