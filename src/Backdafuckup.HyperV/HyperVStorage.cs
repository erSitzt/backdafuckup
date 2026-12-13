using Backdafuckup.Core.HyperV;

namespace Backdafuckup.HyperV;

/// <summary>
/// Where Hyper-V VMs' files are, as storages: a cluster shared volume by its path ("C:\ClusterStorage\Volume1"), seen by
/// every node, or a host's own volume as "HV01|D:\", seen by that host only.
/// </summary>
internal static class HyperVStorage
{
    /// <summary>The id of a host's own volume.</summary>
    public static string HostVolume(string computerName, string path) => $"{computerName}|{path}";

    /// <summary>A storage id as the host it belongs to (null: shared by the cluster's nodes) and its folder.</summary>
    public static (string? Host, string Root) Parse(string id)
    {
        var bar = id.IndexOf('|', StringComparison.Ordinal);
        return bar < 0 ? (null, id) : (id[..bar], id[(bar + 1)..]);
    }

    /// <summary>The storage holding <paramref name="file"/> on <paramref name="host"/>: a CSV first, then a volume of its own; null if none.</summary>
    public static (string Id, string Name)? Of(string file, HyperVHostFacts host)
    {
        foreach (var csv in (host.Cluster?.SharedVolumes ?? []).OrderByDescending(v => v.Path.Length))
        {
            if (Under(file, csv.Path))
            {
                return (csv.Path, csv.Name);
            }
        }

        foreach (var volume in (host.Volumes ?? []).OrderByDescending(v => v.Path.Length))
        {
            if (Under(file, volume.Path))
            {
                return (HostVolume(host.ComputerName, volume.Path), $"{volume.Name} on {host.ComputerName}");
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="file"/> lies in the folder <paramref name="root"/> (Windows paths, case-insensitive).</summary>
    public static bool Under(string file, string root)
    {
        var folder = root.TrimEnd('\\', '/');
        return file.Length > folder.Length && file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && file[folder.Length] is '\\' or '/';
    }

    /// <summary>A path below <paramref name="root"/>, with the root's separator ('\' on a host, '/' for the tests' folders).</summary>
    public static string Join(string root, params string[] parts)
    {
        var separator = root.Contains('/', StringComparison.Ordinal) && !root.Contains('\\', StringComparison.Ordinal) ? '/' : '\\';
        return string.Join(separator, [root.TrimEnd('\\', '/'), .. parts]);
    }

    /// <summary>A VM name as a folder and file name on Windows.</summary>
    public static string SafeName(string name)
    {
        var chars = name.Trim().Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '_' : c).ToArray();
        var safe = new string(chars).TrimEnd('.', ' ');
        return safe.Length == 0 ? "restored-vm" : safe;
    }
}
