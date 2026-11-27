using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.Storage.S3;

/// <summary>
/// Where a repository on S3-compatible object storage is and how to reach it (spec 2026-11-27-0924). Provider quirks are
/// settings: path-style addressing, and checksums only where S3 requires them (many S3-compatible services refuse the
/// newer ones the AWS SDK sends by default).
/// </summary>
public sealed record S3Settings
{
    /// <summary>The service's endpoint, https only (TLS is never turned off), e.g. https://s3.eu-central-1.amazonaws.com.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>The region requests are signed for; services without regions take any (us-east-1).</summary>
    public string Region { get; init; } = "us-east-1";

    public required string Bucket { get; init; }

    /// <summary>The repository's folder in the bucket ("" for the whole bucket), without leading or trailing '/'.</summary>
    public string Prefix { get; init; } = string.Empty;

    /// <summary>Addresses the bucket in the path (https://endpoint/bucket/key) rather than in the host name.</summary>
    public bool PathStyle { get; init; } = true;

    /// <summary>Sends and checks the SDK's newer checksums only where S3 requires them; integrity on upload is Content-MD5.</summary>
    public bool ChecksumsWhenRequired { get; init; } = true;

    /// <summary>The system's certificate authorities, or exactly the pinned keys (a service with its own certificate).</summary>
    public TlsTrustMode TrustMode { get; init; } = TlsTrustMode.SystemCa;

    /// <summary>SHA-256 of the pinned certificates' public keys (hex), with <see cref="TlsTrustMode.Pinned"/>.</summary>
    public IReadOnlyList<string> PinnedSpkiSha256 { get; init; } = [];

    public required string AccessKey { get; init; }

    public required string SecretKey { get; init; }

    /// <summary>How long one request may take.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The settings checked: an https endpoint, a valid bucket name and prefix, keys.</summary>
    public S3Settings Validated()
    {
        if (!Endpoint.IsAbsoluteUri || Endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException($"The endpoint '{Endpoint}' must be an https URL: TLS is never turned off.", nameof(Endpoint));
        }

        if (Bucket.Length is < 3 or > 63 || Bucket.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.')))
        {
            throw new ArgumentException($"'{Bucket}' is not a bucket name (3–63 lower-case letters, digits, '-' and '.').", nameof(Bucket));
        }

        var prefix = Prefix.Trim().Trim('/');
        if (prefix.Split('/').Any(p => p is "." or "..") || prefix.Contains("//", StringComparison.Ordinal) || prefix.Any(char.IsControl))
        {
            throw new ArgumentException($"'{Prefix}' is not a folder in a bucket.", nameof(Prefix));
        }

        if (string.IsNullOrWhiteSpace(AccessKey) || string.IsNullOrEmpty(SecretKey))
        {
            throw new ArgumentException("An access key and its secret are needed.", nameof(AccessKey));
        }

        if (TrustMode == TlsTrustMode.Pinned && PinnedSpkiSha256.Count == 0)
        {
            throw new ArgumentException("No pinned key: pin the certificate the endpoint presents, or trust the system's certificate authorities.", nameof(PinnedSpkiSha256));
        }

        return this with { Prefix = prefix, Region = string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region.Trim() };
    }

    /// <summary>"s3://bucket/prefix at https://endpoint", for messages.</summary>
    public string Location => $"s3://{Bucket}{(Prefix.Length > 0 ? "/" + Prefix : string.Empty)} at {Endpoint.GetLeftPart(UriPartial.Authority)}";
}
