using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Backdafuckup.Agent.Protocol;

/// <summary>
/// The VSS errors (vsserror.h) in words: their name and what they mean for the person running the backup. Used by the
/// agents, and by the server for messages of older agents that only name the code.
/// </summary>
public static class VssErrorText
{
    /// <summary>Windows reserves this much for the shadow copy storage of a volume at least.</summary>
    public const long MinimumShadowStorageBytes = 320L << 20;

    private static readonly Regex Code = new(@"0x(8004[0-9A-Fa-f]{4}|80070005)", RegexOptions.CultureInvariant);

    public static string Name(int hr) => unchecked((uint)hr) switch
    {
        0x80042301 => "VSS_E_BAD_STATE",
        0x80042302 => "VSS_E_UNEXPECTED",
        0x80042306 => "VSS_E_PROVIDER_VETO",
        0x8004230C => "VSS_E_VOLUME_NOT_SUPPORTED",
        0x8004230E => "VSS_E_VOLUME_NOT_SUPPORTED_BY_PROVIDER",
        0x8004230F => "VSS_E_UNEXPECTED_PROVIDER_ERROR",
        0x80042313 => "VSS_E_FLUSH_WRITES_TIMEOUT",
        0x80042314 => "VSS_E_HOLD_WRITES_TIMEOUT",
        0x80042315 => "VSS_E_UNEXPECTED_WRITER_ERROR",
        0x80042316 => "VSS_E_SNAPSHOT_SET_IN_PROGRESS",
        0x80042317 => "VSS_E_MAX_SNAPSHOTS_REACHED",
        0x80042318 => "VSS_E_WRITER_INFRASTRUCTURE",
        0x80042319 => "VSS_E_WRITER_NOT_RESPONDING",
        0x8004231F => "VSS_E_INSUFFICIENT_STORAGE",
        0x800423F0 => "VSS_E_WRITERERROR_INCONSISTENTSNAPSHOT",
        0x800423F1 => "VSS_E_WRITERERROR_OUTOFRESOURCES",
        0x800423F2 => "VSS_E_WRITERERROR_TIMEOUT",
        0x800423F3 => "VSS_E_WRITERERROR_RETRYABLE",
        0x800423F4 => "VSS_E_WRITERERROR_NONRETRYABLE",
        0x80070005 => "E_ACCESSDENIED",
        _ => "0x" + hr.ToString("X8", CultureInfo.InvariantCulture),
    };

    /// <summary>What the error means and what helps; null for errors without a known cause.</summary>
    public static string? Explain(int hr) => unchecked((uint)hr) switch
    {
        0x8004231F => "a volume has too little free space for its shadow copy storage. Windows needs at least 320 MB free on it, " +
                      "more when much is written during the backup; free some space on it, or move its shadow copy storage to another " +
                      "volume (vssadmin add shadowstorage)",
        0x80042317 => "a volume already holds the maximum of 64 shadow copies; delete old ones (vssadmin delete shadows, or the " +
                      "restore points of System Protection)",
        0x80042316 => "another program is taking shadow copies at the same moment (another backup, System Protection); the backup " +
                      "is retried",
        0x8004230C or 0x8004230E => "a volume does not support shadow copies (only NTFS and ReFS volumes do)",
        0x80042313 or 0x80042314 => "Windows could not hold the writes of the volumes long enough (heavy disk load); the backup is retried",
        0x80042306 or 0x8004230F => "the shadow copy provider refused; the Windows application log (sources VSS and volsnap) names the cause",
        0x80042318 or 0x80042319 or 0x80042315 => "a VSS writer does not answer; 'vssadmin list writers' on the computer shows which, and " +
                      "restarting its service usually helps",
        0x80042302 => "VSS failed unexpectedly; the Windows application log (source VSS) names the cause",
        0x80070005 => "the agent lacks the rights for shadow copies; it has to run as Local System or as an administrator",
        _ => null,
    };

    /// <summary>
    /// The text of a failed shadow copy set: the step and error by name instead of the bare code, what it means, and for
    /// a lack of space the free space of the volumes (the smallest first).
    /// </summary>
    /// <param name="nativeError">The VSS requester's text, e.g. "DoSnapshotSet failed (0x8004231F)".</param>
    public static string DescribeFailure(int hr, string? nativeError, IReadOnlyList<VolumeSpace>? volumes = null)
    {
        var name = Name(hr);
        var code = "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
        var step = string.IsNullOrWhiteSpace(nativeError) ? "VSS failed" : nativeError!.Trim();
        step = step.Replace("(" + code + ")", string.Empty).Replace(code, string.Empty).Trim().TrimEnd(':').Trim();
        var text = new System.Text.StringBuilder(name == code ? $"{step} with {code}" : $"{step} with {name} ({code})");
        if (Explain(hr) is { } meaning)
        {
            text.Append(": ").Append(meaning);
        }

        if (unchecked((uint)hr) == 0x8004231F && volumes is { Count: > 0 })
        {
            text.Append(". Free space: ").Append(string.Join(", ", volumes.OrderBy(v => v.FreeBytes).Select(v =>
                $"{v.Name} {Size(v.FreeBytes)} of {Size(v.TotalBytes)}{(v.FreeBytes < MinimumShadowStorageBytes ? " (too little)" : string.Empty)}")));
        }

        return text.Append('.').ToString();
    }

    /// <summary>
    /// A message from an agent that names a VSS code but not what it means (agents before this text existed), with the
    /// meaning added; other messages as they are.
    /// </summary>
    public static string Annotate(string message)
    {
        if (message is null || Code.Match(message) is not { Success: true } match)
        {
            return message ?? string.Empty;
        }

        var hr = unchecked((int)uint.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return Explain(hr) is { } meaning && message.IndexOf(meaning, StringComparison.Ordinal) < 0
            ? $"{message.TrimEnd().TrimEnd('.')} ({Name(hr)}: {meaning})."
            : message;
    }

    private static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
        : (bytes >> 20).ToString(CultureInfo.InvariantCulture) + " MB";
}

/// <summary>A volume by the name the user knows it by (drive letter, mount point or label), with its size and free space.</summary>
public sealed class VolumeSpace
{
    public VolumeSpace(string name, long totalBytes, long freeBytes)
    {
        Name = name;
        TotalBytes = totalBytes;
        FreeBytes = freeBytes;
    }

    public string Name { get; }

    public long TotalBytes { get; }

    public long FreeBytes { get; }
}
