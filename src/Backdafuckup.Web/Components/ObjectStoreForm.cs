using Backdafuckup.Contracts;

namespace Backdafuckup.Web.Components;

/// <summary>The fields of a repository on S3-compatible object storage, as the add and edit forms hold them.</summary>
public sealed class ObjectStoreForm
{
    public string Endpoint { get; set; } = "https://";

    public string Region { get; set; } = "us-east-1";

    public string Bucket { get; set; } = string.Empty;

    public string Prefix { get; set; } = string.Empty;

    public bool PathStyle { get; set; } = true;

    public bool ChecksumsWhenRequired { get; set; } = true;

    public bool Pinned { get; set; }

    public string Pin { get; set; } = string.Empty;

    public string AccessKey { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public long? QuotaGiB { get; set; }

    public int MinRepackAgeDays { get; set; }

    public int RepackUnusedPercent { get; set; } = 50;

    public bool TakeOver { get; set; }

    /// <summary>Immutable restore points with S3 Object Lock (a new repository only).</summary>
    public bool ObjectLock { get; set; }

    /// <summary>"Compliance" or "Governance".</summary>
    public string ObjectLockMode { get; set; } = "Compliance";

    public int ImmutableDays { get; set; } = 30;

    public bool ConfirmCompliance { get; set; }

    public ObjectStoreRequestDto ToRequest() => new()
    {
        Endpoint = Endpoint.Trim(),
        Region = Region.Trim(),
        Bucket = Bucket.Trim(),
        Prefix = Prefix.Trim(),
        PathStyle = PathStyle,
        ChecksumsWhenRequired = ChecksumsWhenRequired,
        TrustMode = Pinned ? "Pinned" : "SystemCa",
        PinnedSpkiSha256 = Pinned && Pin.Trim().Length > 0 ? [Pin.Trim()] : [],
        AccessKey = AccessKey.Trim(),
        SecretKey = SecretKey.Length > 0 ? SecretKey : null,
        QuotaGiB = QuotaGiB,
        MinRepackAgeDays = MinRepackAgeDays,
        RepackUnusedPercent = RepackUnusedPercent,
        TakeOver = TakeOver,
        ObjectLockMode = ObjectLock ? ObjectLockMode : null,
        ImmutableDays = ImmutableDays,
        ConfirmCompliance = ObjectLock && ObjectLockMode == "Compliance" && ConfirmCompliance,
    };

    public static ObjectStoreForm From(ObjectStoreInfoDto info) => new()
    {
        Endpoint = info.Endpoint,
        Region = info.Region,
        Bucket = info.Bucket,
        Prefix = info.Prefix,
        PathStyle = info.PathStyle,
        ChecksumsWhenRequired = info.ChecksumsWhenRequired,
        Pinned = info.TrustMode == "Pinned",
        Pin = info.PinnedSpkiSha256.FirstOrDefault() ?? string.Empty,
        AccessKey = info.AccessKey,
        QuotaGiB = info.QuotaGiB,
        MinRepackAgeDays = info.MinRepackAgeDays,
        RepackUnusedPercent = info.RepackUnusedPercent,
        ObjectLock = info.ObjectLockMode is not null,
        ObjectLockMode = info.ObjectLockMode == "governance" ? "Governance" : "Compliance",
        ImmutableDays = info.ImmutableDays,
    };
}
