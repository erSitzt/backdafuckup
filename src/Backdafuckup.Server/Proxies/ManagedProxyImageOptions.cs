using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// Another image for managed proxy VMs than the pinned Debian cloud image (section <c>ManagedProxies:Image</c>), such as the
/// proxy appliance that <c>deploy/appliance/build.sh</c> makes; it writes these settings into its
/// <c>image-settings.json</c>. The image has the same form: a tar (optionally xz) whose disk file is a raw disk.
/// </summary>
public sealed partial class ManagedProxyImageOptions
{
    /// <summary>Short and stable: it goes into the template's name in the vCenter.</summary>
    public string? Version { get; set; }

    /// <summary>The file in the server's managed-proxy-images folder.</summary>
    public string? FileName { get; set; }

    /// <summary>Its SHA-512 (128 hex digits); the server uses no other file.</summary>
    public string? Sha512 { get; set; }

    /// <summary>Where the server downloads it (https); without one the admin copies or uploads the file.</summary>
    public string? Url { get; set; }

    /// <summary>The raw disk inside the tar.</summary>
    public string DiskFile { get; set; } = "disk.raw";

    /// <summary>The release these settings name, or null when no version is set.</summary>
    public ManagedProxyImageRelease? Release() =>
        string.IsNullOrWhiteSpace(Version) || Problem() is not null
            ? null
            : new ManagedProxyImageRelease(Version, FileName!, string.IsNullOrWhiteSpace(Url) ? null : new Uri(Url), Sha512!.ToLowerInvariant(), DiskFile);

    /// <summary>What is wrong with the settings, naming the setting; null when they are fine or not set.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Version) && string.IsNullOrWhiteSpace(FileName) && string.IsNullOrWhiteSpace(Sha512) && string.IsNullOrWhiteSpace(Url))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(Version) || !VersionPattern().IsMatch(Version))
        {
            return $"ManagedProxies:Image:Version '{Version}': lower-case letters, digits, '.' and '-', at most 40 characters (it goes into template names).";
        }

        if (string.IsNullOrWhiteSpace(FileName) || FileName != Path.GetFileName(FileName) || FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !(FileName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) || FileName.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)))
        {
            return $"ManagedProxies:Image:FileName '{FileName}': a file name (no folder) ending in .tar or .tar.xz.";
        }

        if (string.IsNullOrWhiteSpace(Sha512) || !Sha512Pattern().IsMatch(Sha512))
        {
            return "ManagedProxies:Image:Sha512: the image's SHA-512 as 128 hex digits.";
        }

        if (!string.IsNullOrWhiteSpace(Url) && !(Uri.TryCreate(Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps))
        {
            return $"ManagedProxies:Image:Url '{Url}': an https address, or leave it out to copy or upload the file.";
        }

        return string.IsNullOrWhiteSpace(DiskFile) ? "ManagedProxies:Image:DiskFile: the name of the raw disk inside the tar." : null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{0,39}$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[0-9a-fA-F]{128}$")]
    private static partial Regex Sha512Pattern();

    /// <summary>Stops the server's start with the reason, rather than deploying proxy VMs from a half-set image.</summary>
    public sealed class Validator : IValidateOptions<ManagedProxyImageOptions>
    {
        public ValidateOptionsResult Validate(string? name, ManagedProxyImageOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.Problem() is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
        }
    }
}
