using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>A user profile on the computer (from the profile list).</summary>
public sealed class UserProfile
{
    public UserProfile(string sid, string path)
    {
        Sid = sid;
        Path = path;
    }

    public string Sid { get; }

    /// <summary>The profile folder (<c>C:\Users\alice</c>).</summary>
    public string Path { get; }
}

/// <summary>What a profile's registry says about its folders.</summary>
public sealed class ProfileShellFolders
{
    /// <summary>The values of its <c>User Shell Folders</c> key, as stored (not expanded).</summary>
    public Dictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Its OneDrive folders on this computer (<c>Software\Microsoft\OneDrive\Accounts\*\UserFolder</c>).</summary>
    public List<string> OneDriveFolders { get; } = new List<string>();
}

/// <summary>The computer's user profiles and their registry; Windows reads the profile list and each profile's hive.</summary>
public interface IKnownFolderRegistry
{
    /// <summary>The profiles of local, domain and Entra ID users.</summary>
    IReadOnlyList<UserProfile> Profiles();

    /// <summary>The profile's shell folders; throws when its registry cannot be read.</summary>
    ProfileShellFolders Read(UserProfile profile);
}

/// <summary>The known folders found: per profile for the log, and the folders to back up.</summary>
public sealed class KnownFolderResult
{
    public List<MachineProfileFolders> Profiles { get; } = new List<MachineProfileFolders>();

    /// <summary>Existing folders on this computer, without duplicates and without folders inside another one.</summary>
    public List<string> Folders { get; } = new List<string>();
}

/// <summary>
/// Finds the known folders (Desktop, Documents, …) of every user profile wherever the profile keeps them: its
/// <c>User Shell Folders</c> values, which also say where OneDrive or a policy moved them (spec 2026-12-08-1222).
/// A folder on a share is not on this computer and is left out; one that cannot be read or expanded is named.
/// </summary>
public static class KnownFolders
{
    private const string ShellFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";

    /// <summary>The registry values of each known folder (the classic name first, then its KNOWNFOLDERID) and its default folder name.</summary>
    private static readonly Dictionary<string, (string[] Values, string Default)> Names = new Dictionary<string, (string[], string)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Desktop"] = (new[] { "Desktop", "{754AC886-DF64-4CBA-86B5-F7FBF4FBCEF5}" }, "Desktop"),
        ["Documents"] = (new[] { "Personal", "{F42EE2D3-909F-4907-8871-4C22FC0BF756}" }, "Documents"),
        ["Pictures"] = (new[] { "My Pictures", "{0DDD015D-B06C-45D5-8C4C-F59713854639}" }, "Pictures"),
        ["Downloads"] = (new[] { "{374DE290-123F-4565-9164-39C4925E467B}", "{7D83EE9B-2244-4E70-B1F5-5393042AF1E4}" }, "Downloads"),
        ["Music"] = (new[] { "My Music", "{A0C69A99-21C8-4671-8703-7934162FCF1D}" }, "Music"),
        ["Videos"] = (new[] { "My Video", "{35286A68-3C57-41A1-BBB1-0EAE73D76C95}" }, "Videos"),
        ["Favorites"] = (new[] { "Favorites" }, "Favorites"),
    };

    /// <summary>The key whose values say where a profile keeps its folders, relative to its hive.</summary>
    public static string Key => ShellFoldersKey;

    /// <param name="names">Known folder names (<see cref="MachineProtocol.KnownFolderNames"/>); unknown ones are ignored.</param>
    /// <param name="expand">Expands the computer's environment variables (<c>%SystemDrive%</c>); <c>%USERPROFILE%</c> is the profile's path already.</param>
    /// <param name="exists">Whether a folder exists on this computer.</param>
    public static KnownFolderResult Resolve(IKnownFolderRegistry registry, IEnumerable<string> names, Func<string, string> expand, Func<string, bool> exists)
    {
        if (registry is null)
        {
            throw new ArgumentNullException(nameof(registry));
        }

        var wanted = MachineProtocol.KnownFolderNames.Where(n => names.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        var result = new KnownFolderResult();
        var found = new List<string>();
        foreach (var profile in registry.Profiles())
        {
            var trimmed = profile.Path.TrimEnd('\\');
            var entry = new MachineProfileFolders { User = trimmed.Substring(trimmed.LastIndexOf('\\') + 1), Profile = profile.Path };
            ProfileShellFolders shell;
            try
            {
                shell = registry.Read(profile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                // Without its settings the profile's default folders are taken; the log says so.
                shell = new ProfileShellFolders();
                entry.Note = $"its settings cannot be read ({ex.Message}); the default folders are taken";
            }

            foreach (var name in wanted)
            {
                var folder = Find(profile, shell, name, expand, exists);
                entry.Folders.Add(folder);
                if (folder.Place is KnownFolderPlaces.Local or KnownFolderPlaces.OneDrive)
                {
                    found.Add(folder.Path);
                }
            }

            result.Profiles.Add(entry);
        }

        result.Folders.AddRange(Outermost(found));
        return result;
    }

    private static MachineKnownFolder Find(UserProfile profile, ProfileShellFolders shell, string name, Func<string, string> expand, Func<string, bool> exists)
    {
        var (values, fallback) = Names[name];
        var stored = values.Select(v => shell.Values.TryGetValue(v, out var value) ? value : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var raw = stored ?? @"%USERPROFILE%\" + fallback;
        var path = Expand(raw, profile, expand);
        if (path is null)
        {
            return new MachineKnownFolder { Name = name, Path = string.Empty, Place = KnownFolderPlaces.Unresolved, Note = $"{raw} cannot be expanded" };
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new MachineKnownFolder { Name = name, Path = path, Place = KnownFolderPlaces.Share, Note = "on a share, not on this computer" };
        }

        if (!exists(path))
        {
            return new MachineKnownFolder { Name = name, Path = path, Place = KnownFolderPlaces.Missing };
        }

        var inOneDrive = shell.OneDriveFolders.Any(root => Inside(path, root.TrimEnd('\\')));
        return new MachineKnownFolder { Name = name, Path = path, Place = inOneDrive ? KnownFolderPlaces.OneDrive : KnownFolderPlaces.Local };
    }

    /// <summary>The value with the profile's path for <c>%USERPROFILE%</c> and the computer's other variables; null if a variable stays.</summary>
    private static string? Expand(string raw, UserProfile profile, Func<string, string> expand)
    {
        var value = raw.Trim();
        var at = value.IndexOf("%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            value = value.Substring(0, at) + profile.Path.TrimEnd('\\') + value.Substring(at + "%USERPROFILE%".Length);
            at = value.IndexOf("%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        value = expand(value);
        if (value.IndexOf('%') >= 0)
        {
            return null;
        }

        value = value.TrimEnd('\\');
        return value.Length == 2 && value[1] == ':' ? value + "\\" : value;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it, case-insensitive.</summary>
    public static bool Inside(string path, string folder) =>
        folder.Length > 0 && (string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) ||
                              path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>The folders without duplicates and without those inside another one, in their first order.</summary>
    public static List<string> Outermost(IEnumerable<string> folders)
    {
        var all = folders.Select(f => f.Length == 3 && f[1] == ':' ? f : f.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all.Where(f => !all.Any(other => !string.Equals(other, f, StringComparison.OrdinalIgnoreCase) && Inside(f, other))).ToList();
    }
}
