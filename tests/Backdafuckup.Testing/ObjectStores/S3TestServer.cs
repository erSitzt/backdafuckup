using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Tls;
using Backdafuckup.Storage.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Backdafuckup.Testing.ObjectStores;

/// <summary>
/// An S3-compatible service in a container for tests (spec 2026-11-27-0924): RustFS (Apache-2.0) or SILO, the community
/// fork of MinIO (AGPL-3.0). Both serve https with a certificate made for the test, which the settings pin; TLS is never
/// off, also here.
/// </summary>
public sealed class S3TestServer : IAsyncDisposable
{
    public const string RustFsImage = "rustfs/rustfs:1.0.6";

    public const string SiloImage = "pgsty/silo:RELEASE.2026-11-12T00-00-00Z";

    public const string AccessKey = "bdfu-test-access";

    public const string SecretKey = "bdfu-test-secret-key";

    private readonly IContainer _container;

    private S3TestServer(string name, IContainer container, string spkiSha256)
    {
        Name = name;
        _container = container;
        SpkiSha256 = spkiSha256;
    }

    /// <summary>"RustFS" or "SILO".</summary>
    public string Name { get; }

    /// <summary>SHA-256 of the test certificate's public key (hex).</summary>
    public string SpkiSha256 { get; }

    public Uri Endpoint => new($"https://{_container.Hostname}:{_container.GetMappedPublicPort(9000)}");

    public static Task<S3TestServer> StartRustFsAsync(CancellationToken cancellationToken) =>
        StartAsync("RustFS", RustFsImage, "/health", cancellationToken, (builder, cert, key) => builder
            .WithResourceMapping(cert, "/certs/rustfs_cert.pem")
            .WithResourceMapping(key, "/certs/rustfs_key.pem")
            .WithEnvironment("RUSTFS_ACCESS_KEY", AccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", SecretKey)
            .WithEnvironment("RUSTFS_TLS_PATH", "/certs"));

    public static Task<S3TestServer> StartSiloAsync(CancellationToken cancellationToken) =>
        StartAsync("SILO", SiloImage, "/minio/health/ready", cancellationToken, (builder, cert, key) => builder
            .WithResourceMapping(cert, "/certs/public.crt")
            .WithResourceMapping(key, "/certs/private.key")
            .WithEnvironment("MINIO_ROOT_USER", AccessKey)
            .WithEnvironment("MINIO_ROOT_PASSWORD", SecretKey)
            .WithCommand("silo", "server", "/data", "--address", ":9000", "--certs-dir", "/certs"));

    /// <summary>The settings of a repository in <paramref name="bucket"/> under <paramref name="prefix"/>, the test certificate pinned.</summary>
    public S3Settings Settings(string bucket, string prefix = "") => new()
    {
        Endpoint = Endpoint,
        Bucket = bucket,
        Prefix = prefix,
        AccessKey = AccessKey,
        SecretKey = SecretKey,
        TrustMode = TlsTrustMode.Pinned,
        PinnedSpkiSha256 = [SpkiSha256],
    };

    /// <summary>
    /// Creates a bucket (only tests do; the product never creates or deletes one), with <paramref name="objectLock"/>
    /// one with Object Lock and versioning. A service that is still starting ("Server not initialized yet", 503) is asked
    /// again for up to a minute.
    /// </summary>
    public async Task CreateBucketAsync(string bucket, CancellationToken cancellationToken, bool objectLock = false)
    {
        using var client = new AmazonS3Client(new BasicAWSCredentials(AccessKey, SecretKey), new AmazonS3Config
        {
            ServiceURL = Endpoint.ToString(),
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            HttpClientFactory = new PinnedFactory(SpkiSha256),
        });
        var until = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            try
            {
                await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket, ObjectLockEnabledForBucket = objectLock }, cancellationToken);
                return;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                return; // There already (another test of the class).
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && DateTime.UtcNow < until)
            {
                await Task.Delay(500, cancellationToken);
            }
        }
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private static async Task<S3TestServer> StartAsync(
        string name, string image, string healthPath, CancellationToken cancellationToken, Func<ContainerBuilder, byte[], byte[], ContainerBuilder> configure)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        var spki = CertificatePinning.SpkiSha256(certificate);
        var builder = configure(
                new ContainerBuilder(image).WithPortBinding(9000, true),
                Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()),
                Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r
                .ForPort(9000).ForPath(healthPath).UsingTls()
                .UsingHttpMessageHandler(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, [spki]) } })));
        var container = builder.Build();
        await container.StartAsync(cancellationToken);
        return new S3TestServer(name, container, spki);
    }

    private sealed class PinnedFactory(string spki) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
            new(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, [spki]) } });
    }
}
