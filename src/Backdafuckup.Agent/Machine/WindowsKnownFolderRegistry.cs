using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Backdafuckup.Agent.Core.Machine;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Agent.Machine;

/// <summary>
/// The user profiles of this computer and where each keeps its folders (spec 2026-12-08-1222). A profile logged on has its
/// hive loaded under <c>HKEY_USERS</c>. For one that is not, a copy of its <c>NTUSER.DAT</c> (with its logs) is opened as
/// an application hive: the user's own file is never loaded, so a logon at that moment finds it free.
/// </summary>
internal sealed class WindowsKnownFolderRegistry : IKnownFolderRegistry
{
    private const string ProfileList = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string OneDriveAccounts = @"Software\Microsoft\OneDrive\Accounts";
    private const int KeyRead = 0x20019;
    private const int ProcessAppKey = 1;

    public IReadOnlyList<UserProfile> Profiles()
    {
        var profiles = new List<UserProfile>();
        using var list = Registry.LocalMachine.OpenSubKey(ProfileList);
        if (list is null)
        {
            return profiles;
        }

        foreach (var sid in list.GetSubKeyNames())
        {
            // Local and domain users (S-1-5-21-…) and Entra ID users (S-1-12-1-…); not system accounts, not a ".bak" copy.
            if (!(sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) || sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase)) ||
                sid.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var key = list.OpenSubKey(sid);
            if (key?.GetValue("ProfileImagePath") is string raw && Environment.ExpandEnvironmentVariables(raw) is { Length: > 0 } path && Directory.Exists(path))
            {
                profiles.Add(new UserProfile(sid, path.TrimEnd('\\')));
            }
        }

        return profiles.OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ProfileShellFolders Read(UserProfile profile)
    {
        using (var loaded = Registry.Users.OpenSubKey(profile.Sid))
        {
            if (loaded is not null)
            {
                return Read(loaded);
            }
        }

        var hive = Path.Combine(profile.Path, "NTUSER.DAT");
        if (!File.Exists(hive))
        {
            throw new IOException($"{hive} does not exist");
        }

        var copy = Path.Combine(Path.GetTempPath(), "bdfu-hive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copy);
        try
        {
            foreach (var file in new[] { "NTUSER.DAT", "NTUSER.DAT.LOG1", "NTUSER.DAT.LOG2" })
            {
                var source = Path.Combine(profile.Path, file);
                if (File.Exists(source))
                {
                    File.Copy(source, Path.Combine(copy, file));
                }
            }

            var status = RegLoadAppKey(Path.Combine(copy, "NTUSER.DAT"), out var handle, KeyRead, ProcessAppKey, 0);
            if (status != 0)
            {
                throw new IOException($"its NTUSER.DAT cannot be opened: {new Win32Exception(status).Message}");
            }

            using (handle)
            using (var root = RegistryKey.FromHandle(handle))
            {
                return Read(root);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(copy, recursive: true);
            }
            catch (IOException)
            {
                // Left for the next cleanup of the temp folder.
            }
            catch (UnauthorizedAccessException)
            {
                // As above.
            }
        }
    }

    private static ProfileShellFolders Read(RegistryKey hive)
    {
        var folders = new ProfileShellFolders();
        using (var shell = hive.OpenSubKey(KnownFolders.Key))
        {
            foreach (var name in shell?.GetValueNames() ?? Array.Empty<string>())
            {
                if (shell!.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value)
                {
                    folders.Values[name] = value;
                }
            }
        }

        using (var accounts = hive.OpenSubKey(OneDriveAccounts))
        {
            foreach (var account in accounts?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var key = accounts!.OpenSubKey(account);
                if (key?.GetValue("UserFolder") is string { Length: > 0 } folder)
                {
                    folders.OneDriveFolders.Add(folder.TrimEnd('\\'));
                }
            }
        }

        return folders;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadAppKey(string file, out SafeRegistryHandle key, int samDesired, int options, int reserved);
}
