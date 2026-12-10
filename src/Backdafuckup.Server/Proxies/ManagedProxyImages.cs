using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Hosting;
using Microsoft.Extensions.Options;
using SharpCompress.Compressors.Xz;

namespace Backdafuckup.Server.Proxies;

/// <summary>A cloud image build that managed proxy VMs run: where it is published and its SHA-512.</summary>
/// <param name="Version">Short and stable: it goes into the template's name.</param>
/// <param name="Url">Where it is downloaded from; null for an image the admin copies or uploads.</param>
public sealed record ManagedProxyImageRelease(string Version, string FileName, Uri? Url, string Sha512, string DiskFile);

/// <summary>What the server has of the pinned image.</summary>
/// <param name="Problem">Why the last download started from the console failed.</param>
/// <param name="Downloading">A download started from the console runs; <paramref name="DownloadedBytes"/> of <paramref name="DownloadTotal"/> so far.</param>
/// <param name="FromSettings">The image is set by <c>ManagedProxies:Image</c>, not the pinned Debian cloud image.</param>
public sealed record ManagedProxyImageState(
    string Version,
    string FileName,
    Uri? Url,
    string Sha512,
    bool Present,
    long? Bytes,
    long? DiskBytes,
    string? Problem,
    bool Downloading = false,
    long? DownloadedBytes = null,
    long? DownloadTotal = null,
    bool FromSettings = false);

/// <summary>
/// The cloud image of managed proxy VMs (spec 2026-12-10-1653): one pinned, dated Debian build per product release,
/// downloaded from cloud.debian.org or uploaded by the admin, kept only when its SHA-512 is the pinned one (Debian
/// publishes no signature for cloud images, only SHA512SUMS over HTTPS). Its <c>disk.raw</c> is read straight out of the
/// <c>tar.xz</c> for the template upload. The setting <c>ManagedProxies:Image</c> names another image instead, such as the
/// proxy appliance.
/// </summary>
public sealed class ManagedProxyImages(
    ServerPaths paths,
    IHttpClientFactory clients,
    IHostApplicationLifetime lifetime,
    ILogger<ManagedProxyImages> logger,
    IOptions<ManagedProxyImageOptions>? options = null)
{
    public const string ClientName = "managed-proxy-image";

    /// <summary>The build this release of the server uses (Debian 13 "trixie", genericcloud, amd64).</summary>
    public static readonly ManagedProxyImageRelease Pinned = new(
        "debian13-20261209-2687",
        "debian-13-genericcloud-amd64-20261209-2687.tar.xz",
        new Uri("https://cloud.debian.org/images/cloud/trixie/20261209-2687/debian-13-genericcloud-amd64-20261209-2687.tar.xz"),
        "241ebb6ed49df07ea170c385ffe28ccc0f1a0e383bf53ce9ebbfdd95bf996c07a7c45cb1704cd9144438ffae01be766da05eb6c8595b9da1a8922d021cab16e5",
        "disk.raw");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private Verified? _verified;
    private Task? _download;
    private string? _downloadProblem;
    private long _downloaded;
    private long? _downloadTotal;

    /// <summary>The release in use: the setting's, or the pinned one (tests set their own small one).</summary>
    internal ManagedProxyImageRelease Release { get; set; } = options?.Value.Release() ?? Pinned;

    public string Directory => Path.Combine(paths.DataDirectory, "managed-proxy-images");

    private string FilePath => Path.Combine(Directory, Release.FileName);

    public ManagedProxyImageState State()
    {
        var file = new FileInfo(FilePath);
        var verified = _verified is { } v && v.Release == Release ? v : null;
        lock (_lock)
        {
            var downloading = _download is { IsCompleted: false };
            return new ManagedProxyImageState(Release.Version, Release.FileName, Release.Url, Release.Sha512, file.Exists, file.Exists ? file.Length : null, verified?.DiskBytes,
                downloading ? null : _downloadProblem, downloading, downloading ? Interlocked.Read(ref _downloaded) : null, downloading ? _downloadTotal : null,
                Release != Pinned);
        }
    }

    /// <summary>
    /// Downloads and checks the image in the background (a request from the console would time out first); the state
    /// shows the progress, and the problem if it fails. A download that runs already is not started twice.
    /// </summary>
    public ManagedProxyImageState StartDownload()
    {
        lock (_lock)
        {
            if (_download is not { IsCompleted: false })
            {
                _downloadProblem = null;
                Interlocked.Exchange(ref _downloaded, 0);
                _downloadTotal = null;
                _download = Task.Run(async () =>
                {
                    try
                    {
                        await EnsureAsync(new ManagedProxyEndpoints.LoggerLog(logger), lifetime.ApplicationStopping).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Whatever it was (a damaged archive throws more than IOException): the console shows it.
                        logger.LogWarning(ex, "The proxy image download failed: {Message}", ex.Message);
                        lock (_lock)
                        {
                            _downloadProblem = ex.Message;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }, CancellationToken.None);
            }
        }

        return State();
    }

    /// <summary>The image, downloaded first if the server does not have it; checked once per process.</summary>
    public async Task<IManagedProxyImage> EnsureAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_verified is { } done && done.Release == Release && File.Exists(FilePath))
            {
                return new Image(FilePath, Release, done.DiskBytes);
            }

            System.IO.Directory.CreateDirectory(Directory);
            if (File.Exists(FilePath))
            {
                if (await HashAsync(FilePath, cancellationToken).ConfigureAwait(false) == Release.Sha512)
                {
                    return Accept(await DiskBytesAsync(FilePath, Release, cancellationToken).ConfigureAwait(false));
                }

                log.Warning($"The proxy image {FilePath} has another SHA-512 than build {Release.Version}; it is downloaded again.");
                File.Delete(FilePath);
            }

            await DownloadAsync(log, cancellationToken).ConfigureAwait(false);
            return Accept(await DiskBytesAsync(FilePath, Release, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The admin's upload of the image file (installations without internet access); kept only with the pinned SHA-512.</summary>
    public async Task<ManagedProxyImageState> UploadAsync(Stream body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var temporary = FilePath + ".upload";
            string hash;
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                hash = await CopyHashingAsync(body, file, null, null, cancellationToken).ConfigureAwait(false);
            }

            if (hash != Release.Sha512)
            {
                File.Delete(temporary);
                throw new InvalidDataException($"The uploaded file is not {Release.FileName}: its SHA-512 is {hash[..16]}…, expected {Release.Sha512[..16]}… (build {Release.Version}).");
            }

            File.Move(temporary, FilePath, overwrite: true);
            Accept(await DiskBytesAsync(FilePath, Release, cancellationToken).ConfigureAwait(false));
            logger.LogInformation("Proxy image {File} uploaded and checked (SHA-512 of build {Version}).", Release.FileName, Release.Version);
            return State();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Image Accept(long diskBytes)
    {
        _verified = new Verified(Release, diskBytes);
        return new Image(FilePath, Release, diskBytes);
    }

    private async Task DownloadAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        if (Release.Url is not { } url)
        {
            throw new IOException(
                $"The proxy image {Release.FileName} (build {Release.Version}, setting ManagedProxies:Image) has no download address: copy it into {Directory} " +
                "on the backup server, or upload it with PUT /api/managed-proxies/image.");
        }

        var temporary = FilePath + ".download";
        var watch = Stopwatch.StartNew();
        log.Info($"Downloading the proxy image {Release.FileName} from {url.Host} (build {Release.Version}); this happens once.");
        string hash;
        long bytes;
        try
        {
            using var client = clients.CreateClient(ClientName);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"{url} answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            lock (_lock)
            {
                _downloadTotal = response.Content.Headers.ContentLength;
            }

            var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                hash = await CopyHashingAsync(source, file, response.Content.Headers.ContentLength, read => Interlocked.Add(ref _downloaded, read), cancellationToken).ConfigureAwait(false);
                bytes = file.Length;
            }
        }
        catch (HttpRequestException ex)
        {
            File.Delete(temporary);
            throw new IOException(
                $"The proxy image could not be downloaded from {url.Host}:{url.Port} ({ex.Message}). Without internet access, copy {Release.FileName} " +
                $"into {Directory} on the backup server, or upload it with PUT /api/managed-proxies/image.", ex);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        if (hash != Release.Sha512)
        {
            File.Delete(temporary);
            throw new InvalidDataException($"The download of {url} has SHA-512 {hash[..16]}…, not the pinned {Release.Sha512[..16]}…: it was not kept.");
        }

        File.Move(temporary, FilePath, overwrite: true);
        var seconds = Math.Max(0.1, watch.Elapsed.TotalSeconds);
        log.Info(string.Create(CultureInfo.InvariantCulture,
            $"Proxy image downloaded and checked: {bytes / 1048576.0:0} MiB in {seconds:0} s ({bytes / 1048576.0 / seconds:0.0} MiB/s), SHA-512 as pinned."));
    }

    private static async Task<string> CopyHashingAsync(Stream source, Stream target, long? expected, Action<int>? progress, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[1 << 20];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
            progress?.Invoke(read);
            if (total > 8L << 30)
            {
                throw new InvalidDataException("The proxy image is larger than 8 GiB; that is not the pinned build.");
            }
        }

        if (expected is { } length && length != total)
        {
            throw new IOException($"The download ended after {total} of {length} bytes.");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            return Convert.ToHexStringLower(await SHA512.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>The disk's full size, from its tar header (only the start of the archive is unpacked).</summary>
    private static async Task<long> DiskBytesAsync(string path, ManagedProxyImageRelease release, CancellationToken cancellationToken)
    {
        var (stream, length) = await OpenDiskAsync(path, release, cancellationToken).ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
        if (length <= 0 || length % 512 != 0)
        {
            throw new InvalidDataException($"The disk in {release.FileName} has {length} bytes, no whole number of sectors.");
        }

        return length;
    }

    internal static async Task<(Stream Stream, long Length)> OpenDiskAsync(string path, ManagedProxyImageRelease release, CancellationToken cancellationToken)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        Stream? xz = null;
        try
        {
            xz = path.EndsWith(".xz", StringComparison.OrdinalIgnoreCase) ? new XZStream(file) : file;
            var (length, content) = await TarFileReader.OpenAsync(xz, release.DiskFile, cancellationToken).ConfigureAwait(false);
            return (new Owned(content, xz == file ? [file] : [xz, file]), length);
        }
        catch
        {
            xz?.Dispose();
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed record Verified(ManagedProxyImageRelease Release, long DiskBytes);

    private sealed class Image(string path, ManagedProxyImageRelease release, long length) : IManagedProxyImage
    {
        public string Version => release.Version;

        public long Length => length;

        public async Task<Stream> OpenAsync(CancellationToken cancellationToken) => (await OpenDiskAsync(path, release, cancellationToken).ConfigureAwait(false)).Stream;
    }

    /// <summary>The disk's content stream, which closes the decompressor and the file with it.</summary>
    private sealed class Owned(Stream inner, IReadOnlyList<Stream> owners) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                foreach (var owner in owners)
                {
                    owner.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
