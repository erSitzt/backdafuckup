using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// Files a source knows to be written without new times or a new size, read on every run whatever their stamps say (spec
/// 2026-12-04-1144-folder-change-detection): the registry hives the system has loaded, with their logs and transaction files.
/// </summary>
public sealed class FolderAlwaysRead
{
    /// <summary>The loaded hives on this volume, as paths from its root (<c>Users\Alice\NTUSER.DAT</c>).</summary>
    public IReadOnlyCollection<string> Hives { get; set; } = Array.Empty<string>();

    /// <summary>Why the loaded hives could not be found (for the log); null when they were.</summary>
    public string? Remark { get; set; }
}

/// <summary>A folder source that knows which of its files are written without new times.</summary>
public interface IFolderAlwaysRead
{
    FolderAlwaysRead AlwaysRead { get; }
}

/// <summary>The registry hives and the files that belong to each.</summary>
public static class RegistryHives
{
    private static readonly string[] LogSuffixes = { ".LOG", ".LOG1", ".LOG2" };

    /// <summary>
    /// Whether <paramref name="path"/> (from the volume's root) is one of the <paramref name="hives"/> or belongs to one: its
    /// <c>.LOG</c>, <c>.LOG1</c> and <c>.LOG2</c>, and the files of its transaction log (<c>NTUSER.DAT{…}.TM.blf</c>,
    /// <c>NTUSER.DAT{…}.TMContainer….regtrans-ms</c>). The set compares names case-insensitively.
    /// </summary>
    public static bool Covers(ISet<string> hives, string path)
    {
        if (hives is null || hives.Count == 0 || string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (hives.Contains(path))
        {
            return true;
        }

        var slash = path.LastIndexOf('\\');
        var folder = path.Substring(0, slash + 1);
        var name = path.Substring(slash + 1);
        foreach (var suffix in LogSuffixes)
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && hives.Contains(folder + name.Substring(0, name.Length - suffix.Length)))
            {
                return true;
            }
        }

        var brace = name.IndexOf('{');
        return brace > 0
               && (name.EndsWith(".TM.blf", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".regtrans-ms", StringComparison.OrdinalIgnoreCase))
               && hives.Contains(folder + name.Substring(0, brace));
    }

    /// <summary>
    /// The hives of a hive list (its values: <c>\Device\HarddiskVolume3\Users\Alice\NTUSER.DAT</c>) that lie on the volume
    /// whose device is <paramref name="device"/> (<c>\Device\HarddiskVolume3</c>), as paths from its root.
    /// </summary>
    public static List<string> OnVolume(IEnumerable<string> hiveList, string device)
    {
        var found = new List<string>();
        if (hiveList is null || string.IsNullOrEmpty(device))
        {
            return found;
        }

        var prefix = device.TrimEnd('\\') + "\\";
        foreach (var hive in hiveList)
        {
            if (!string.IsNullOrEmpty(hive) && hive.Length > prefix.Length && hive.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(hive.Substring(prefix.Length));
            }
        }

        return found;
    }
}
